using System.Globalization;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Sales;

/// <summary>
/// The transaction category (ADR-0027): a sale leaves the store when two things are true -
/// its day's manifest reached the cloud (so the cloud audited the day against it, and
/// every sale of the day went before the manifest in the FIFO outbox), and it is older
/// than the counter's longest need for it, a return or exchange of that sale. Age alone
/// never qualifies a sale: one whose day is still on its way stays, however old.
/// </summary>
internal sealed class SalesRetention(LocalDatabase database, RetentionSettings settings) : IEdgeRetention
{
    public string Category => "transactions";

    public async Task<RetentionResult> ApplyAsync(RetentionClock clock, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM sales_sales
            WHERE business_date < $before
              AND business_date IN (SELECT business_date FROM sales_days WHERE sent_at < $synced)
            """;
        command.Parameters.AddWithValue("$before", DateOnly.FromDateTime((clock.Now - settings.Transactions).UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$synced", clock.SyncedBefore.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        return new RetentionResult(await command.ExecuteNonQueryAsync(cancellationToken));
    }
}
