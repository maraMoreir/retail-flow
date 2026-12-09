using System.Globalization;
using Microsoft.Data.Sqlite;
using RetailFlow.Coordination.EventualConsistency;

using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Outbox;

internal sealed class OutboxSchema : IEdgeSchema
{
    public string Prefix => "outbox_";

    public string Ddl => """
        CREATE TABLE IF NOT EXISTS outbox_messages (
            id            INTEGER PRIMARY KEY AUTOINCREMENT,
            tenant_id     TEXT NOT NULL,
            aggregate_id  TEXT NOT NULL,
            type          TEXT NOT NULL,
            payload       TEXT NOT NULL,
            trace_parent  TEXT,
            occurred_at   TEXT NOT NULL,
            attempts      INTEGER NOT NULL DEFAULT 0,
            last_error    TEXT,
            confirmed_at  TEXT
        );
        CREATE INDEX IF NOT EXISTS outbox_messages_pending_ix ON outbox_messages (id) WHERE confirmed_at IS NULL;
        """;
}

internal sealed record PendingMessage(long Id, Guid AggregateId, string Type, string Payload, string? TraceParent, int Attempts);

/// <summary>
/// C4 "Local Outbox": sales, cash movements and documents the cloud or SEFAZ has not
/// confirmed yet. The third pillar on the store side - the cloud side is Wolverine's
/// outbox, but here there is no broker and no Postgres, only SQLite and a link that
/// may be down for days.
///
/// A row leaves the pending set only when the cloud confirms it. It is never purged by
/// age (ADR-0027): an unconfirmed sale deleted because it was old is a sale the chain
/// never hears about.
/// </summary>
internal sealed class LocalOutbox(LocalDatabase database)
{
    /// <summary>
    /// Enqueues inside the caller's transaction when one is given - the sale and its
    /// event commit together or not at all.
    /// </summary>
    public async Task EnqueueAsync(OutboxMessage message, SqliteTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (transaction is not null)
        {
            await InsertAsync(transaction.Connection!, transaction, message, cancellationToken);
            return;
        }

        await using var connection = await database.OpenAsync(cancellationToken);
        await InsertAsync(connection, null, message, cancellationToken);
    }

    /// <summary>Oldest first: the cloud must see a store's events in the order they happened.</summary>
    public async Task<IReadOnlyList<PendingMessage>> PendingAsync(int max, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, aggregate_id, type, payload, trace_parent, attempts
            FROM outbox_messages WHERE confirmed_at IS NULL ORDER BY id LIMIT $max
            """;
        command.Parameters.AddWithValue("$max", max);

        var pending = new List<PendingMessage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            pending.Add(new PendingMessage(
                reader.GetInt64(0),
                Guid.Parse(reader.GetString(1)),
                reader.GetString(2),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt32(5)));
        }

        return pending;
    }

    /// <summary>When the oldest message the cloud has not confirmed was written - how long the store has been on its own.</summary>
    public async Task<DateTimeOffset?> OldestPendingAtAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT min(occurred_at) FROM outbox_messages WHERE confirmed_at IS NULL";
        return await command.ExecuteScalarAsync(cancellationToken) is string at
            ? DateTimeOffset.Parse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            : null;
    }

    public async Task<long> PendingCountAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM outbox_messages WHERE confirmed_at IS NULL";
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task ConfirmAsync(IReadOnlyCollection<long> ids, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (ids.Count == 0) return;

        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        foreach (var id in ids)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "UPDATE outbox_messages SET confirmed_at = $at WHERE id = $id AND confirmed_at IS NULL";
            command.Parameters.AddWithValue("$at", at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$id", id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// The cloud refused the message for a business reason. Retrying would refuse it
    /// forever and hold the queue behind it, so it leaves the pending set - but stays,
    /// with its reason, for someone to look at. Never deleted.
    /// </summary>
    public async Task RejectAsync(long id, string reason, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE outbox_messages SET confirmed_at = $at, last_error = $reason WHERE id = $id AND confirmed_at IS NULL";
        command.Parameters.AddWithValue("$at", at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$reason", "rejected: " + reason);
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<(long Id, string Type, string Reason)>> RejectedAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, type, last_error FROM outbox_messages WHERE last_error LIKE 'rejected:%' ORDER BY id";
        var rejected = new List<(long, string, string)>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) rejected.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        return rejected;
    }

    public async Task RecordFailureAsync(IReadOnlyCollection<long> ids, string error, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ids);
        await using var connection = await database.OpenAsync(cancellationToken);
        foreach (var id in ids)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE outbox_messages SET attempts = attempts + 1, last_error = $error WHERE id = $id";
            command.Parameters.AddWithValue("$error", error);
            command.Parameters.AddWithValue("$id", id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task InsertAsync(SqliteConnection connection, SqliteTransaction? transaction, OutboxMessage message, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO outbox_messages (tenant_id, aggregate_id, type, payload, trace_parent, occurred_at)
            VALUES ($tenant, $aggregate, $type, $payload, $trace, $occurred)
            """;
        command.Parameters.AddWithValue("$tenant", message.Tenant.Value.ToString());
        command.Parameters.AddWithValue("$aggregate", message.AggregateId.ToString());
        command.Parameters.AddWithValue("$type", message.Type);
        command.Parameters.AddWithValue("$payload", message.Payload);
        command.Parameters.AddWithValue("$trace", (object?)message.TraceParent ?? DBNull.Value);
        command.Parameters.AddWithValue("$occurred", message.OccurredAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
