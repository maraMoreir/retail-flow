using Microsoft.Data.Sqlite;
using RetailFlow.Cashier;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Cashier;

internal sealed class CashSchema : IEdgeSchema
{
    public string Prefix => "cash_";

    /// <summary>One active session per register, enforced by the file itself - as in the cloud.</summary>
    public string Ddl => """
        CREATE TABLE IF NOT EXISTS cash_sessions (
            id        TEXT PRIMARY KEY,
            register  TEXT NOT NULL,
            status    TEXT NOT NULL,
            version   INTEGER NOT NULL,
            document  TEXT NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS cash_sessions_one_active_uk
            ON cash_sessions (register) WHERE status IN ('Open', 'Closing');

        -- ADR-0038: who may work the tills, as the cloud last sent it (the PIN only as its hash).
        CREATE TABLE IF NOT EXISTS cash_operators (
            id         TEXT PRIMARY KEY,
            matricula  TEXT NOT NULL UNIQUE,
            name       TEXT NOT NULL,
            roles      TEXT NOT NULL,
            pin_hash   TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS cash_operator_state (
            key    TEXT PRIMARY KEY,
            value  TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS cash_operator_failures (
            matricula     TEXT PRIMARY KEY,
            failures      INTEGER NOT NULL,
            locked_until  TEXT
        );
        """;
}

/// <summary>
/// The Store Edge's CashSession store: the aggregate as a document, with a version for
/// optimistic concurrency - the cloud persistence uses jsonb and xmin, which SQLite does
/// not have, so the same guarantees are rebuilt with what it does have.
/// </summary>
internal sealed class EdgeCashSessions(LocalDatabase database)
{
    public sealed record Loaded(CashSession Session, long Version);

    public async Task AddAsync(CashSession session, SqliteTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await WithConnectionAsync(transaction, async (connection, tx) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "INSERT INTO cash_sessions (id, register, status, version, document) VALUES ($id, $register, $status, 1, $doc)";
            Bind(command, session);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task<Loaded?> GetActiveAsync(RegisterId register, SqliteTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        Loaded? found = null;
        await WithConnectionAsync(transaction, async (connection, tx) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "SELECT document, version FROM cash_sessions WHERE register = $register AND status IN ('Open', 'Closing')";
            command.Parameters.AddWithValue("$register", register.Value);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                found = new Loaded(CashSession.Restore(EdgeJson.Read<CashSessionSnapshot>(reader.GetString(0))), reader.GetInt64(1));
            }
        }, cancellationToken);
        return found;
    }

    /// <summary>Every session still open or being counted, on any register.</summary>
    public async Task<IReadOnlyList<Loaded>> ActiveAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT document, version FROM cash_sessions WHERE status IN ('Open', 'Closing')";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var found = new List<Loaded>();
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new Loaded(CashSession.Restore(EdgeJson.Read<CashSessionSnapshot>(reader.GetString(0))), reader.GetInt64(1)));
        }

        return found;
    }

    /// <summary>A session in any state - the till retrying a close finds it closed, not missing.</summary>
    public async Task<Loaded?> GetAsync(CashSessionId id, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT document, version FROM cash_sessions WHERE id = $id";
        command.Parameters.AddWithValue("$id", id.Value.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new Loaded(CashSession.Restore(EdgeJson.Read<CashSessionSnapshot>(reader.GetString(0))), reader.GetInt64(1))
            : null;
    }

    /// <summary>
    /// The business dates some register of this store is still working on - a day is not
    /// over while one of its sessions is open or being counted.
    /// </summary>
    public async Task<IReadOnlySet<DateOnly>> ActiveBusinessDatesAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT document FROM cash_sessions WHERE status IN ('Open', 'Closing')";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var dates = new HashSet<DateOnly>();
        while (await reader.ReadAsync(cancellationToken))
        {
            dates.Add(EdgeJson.Read<CashSessionSnapshot>(reader.GetString(0)).BusinessDate.Value);
        }

        return dates;
    }

    /// <summary>Saves only if nobody else did since <paramref name="expectedVersion"/>.</summary>
    public async Task SaveAsync(CashSession session, long expectedVersion, SqliteTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await WithConnectionAsync(transaction, async (connection, tx) =>
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = "UPDATE cash_sessions SET status = $status, document = $doc, version = version + 1 WHERE id = $id AND version = $version";
            Bind(command, session);
            command.Parameters.AddWithValue("$version", expectedVersion);
            if (await command.ExecuteNonQueryAsync(cancellationToken) != 1) throw new EdgeConcurrencyException($"Cash session {session.Id}");
        }, cancellationToken);
    }

    private static void Bind(SqliteCommand command, CashSession session)
    {
        command.Parameters.AddWithValue("$id", session.Id.Value.ToString());
        command.Parameters.AddWithValue("$register", session.Register.Value);
        command.Parameters.AddWithValue("$status", session.Status.ToString());
        command.Parameters.AddWithValue("$doc", EdgeJson.Write(session.ToSnapshot()));
    }

    private async Task WithConnectionAsync(SqliteTransaction? transaction, Func<SqliteConnection, SqliteTransaction?, Task> work, CancellationToken cancellationToken)
    {
        if (transaction is not null)
        {
            await work(transaction.Connection!, transaction);
            return;
        }

        await using var connection = await database.OpenAsync(cancellationToken);
        await work(connection, null);
    }
}
