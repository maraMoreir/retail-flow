using System.Globalization;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Outbox;

/// <summary>
/// The sync category (ADR-0027): a message leaves by business state, never by age -
/// pending, confirmed, purged. Only confirmed ones go, after a short grace; rejected ones
/// stay for someone to look at; unconfirmed ones stay forever, and when they are old they
/// raise an alert. An old unconfirmed message is a sale that has not reached the chain;
/// deleting it would make it a sale that never happened.
/// </summary>
internal sealed class OutboxRetention(LocalDatabase database, RetentionSettings settings) : IEdgeRetention, ISyncHorizon
{
    public string Category => "sync";

    public async Task<DateTimeOffset?> OldestUnsettledAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT MIN(occurred_at) FROM outbox_messages WHERE confirmed_at IS NULL";
        return await command.ExecuteScalarAsync(cancellationToken) is string oldest
            ? DateTimeOffset.Parse(oldest, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            : null;
    }

    public async Task<RetentionResult> ApplyAsync(RetentionClock clock, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var purge = connection.CreateCommand();
        purge.CommandText = """
            DELETE FROM outbox_messages
            WHERE confirmed_at IS NOT NULL AND confirmed_at < $cutoff
              AND (last_error IS NULL OR last_error NOT LIKE 'rejected:%')
            """;
        purge.Parameters.AddWithValue("$cutoff", Stamp(clock.Now - settings.ConfirmedMessages));
        var purged = await purge.ExecuteNonQueryAsync(cancellationToken);

        await using var stalled = connection.CreateCommand();
        stalled.CommandText = "SELECT COUNT(*) FROM outbox_messages WHERE confirmed_at IS NULL AND occurred_at < $limit";
        stalled.Parameters.AddWithValue("$limit", Stamp(clock.Now - settings.StalledOutbox));
        var waiting = (long)(await stalled.ExecuteScalarAsync(cancellationToken))!;

        return new RetentionResult(purged, waiting == 0 ? null
            : $"{waiting} message(s) unconfirmed for more than {settings.StalledOutbox.TotalHours:0}h - kept, not purged; the link or the cloud needs a look");
    }

    private static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
