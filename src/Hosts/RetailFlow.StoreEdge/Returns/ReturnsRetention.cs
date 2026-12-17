using System.Globalization;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Returns;

/// <summary>
/// The transaction category for returns and exchanges (ADR-0027). They exist at the store
/// for two reasons: so a second return of the same sale cannot take what the first took,
/// and so a till resending a return gets the same answer. Both end with the sale's own
/// window - so a return leaves once it reached the cloud and is older than
/// <see cref="RetentionSettings.Transactions"/>, the window a sale stays for.
///
/// Returns carry no date of their own; the first pass that sees one stamps it in
/// <c>returns_recorded</c>. That moment is never earlier than the return, so both
/// conditions hold later, never sooner: a return is kept a pass longer, never lost early.
/// </summary>
internal sealed class ReturnsRetention(LocalDatabase database, RetentionSettings settings) : IEdgeRetention
{
    public string Category => "returns";

    public async Task<RetentionResult> ApplyAsync(RetentionClock clock, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = (Microsoft.Data.Sqlite.SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using (var stamp = connection.CreateCommand())
        {
            stamp.Transaction = transaction;
            stamp.CommandText = """
                INSERT OR IGNORE INTO returns_recorded (id, recorded_at) SELECT id, $now FROM returns_returns;
                INSERT OR IGNORE INTO returns_recorded (id, recorded_at) SELECT id, $now FROM returns_exchanges;
                """;
            stamp.Parameters.AddWithValue("$now", Stamp(clock.Now));
            await stamp.ExecuteNonQueryAsync(cancellationToken);
        }

        // Both conditions as one bound: synced (before the horizon) and past the window.
        var cutoff = clock.SyncedBefore < clock.Now - settings.Transactions ? clock.SyncedBefore : clock.Now - settings.Transactions;
        int purged;
        await using (var purge = connection.CreateCommand())
        {
            purge.Transaction = transaction;
            purge.CommandText = """
                CREATE TEMP TABLE IF NOT EXISTS returns_leaving (id TEXT PRIMARY KEY);
                DELETE FROM returns_leaving;
                INSERT INTO returns_leaving SELECT id FROM returns_recorded WHERE recorded_at < $cutoff;
                DELETE FROM returns_items WHERE return_id IN (SELECT id FROM returns_leaving);
                DELETE FROM returns_refunds WHERE return_id IN (SELECT id FROM returns_leaving);
                DELETE FROM returns_exchanges WHERE id IN (SELECT id FROM returns_leaving);
                DELETE FROM returns_returns WHERE id IN (SELECT id FROM returns_leaving);
                DELETE FROM returns_recorded WHERE id IN (SELECT id FROM returns_leaving);
                SELECT count(*) FROM returns_leaving;
                """;
            purge.Parameters.AddWithValue("$cutoff", Stamp(cutoff));
            purged = Convert.ToInt32(await purge.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        }

        await transaction.CommitAsync(cancellationToken);
        return new RetentionResult(purged);
    }

    // Fixed-width UTC, so text comparison is time comparison.
    private static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);
}
