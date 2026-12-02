using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Customers;

/// <summary>
/// The customer cache category (ADR-0027: "expurgo agressivo"). A card normally leaves with
/// its sale; this catches the ones no sale came for - a lookup and then a change of mind.
/// It needs no sync condition: the cloud is the copy, the card was only borrowed.
/// </summary>
internal sealed class CustomerRetention(EdgeCustomers customers, RetentionSettings settings) : IEdgeRetention
{
    public string Category => "customer_cache";

    public async Task<RetentionResult> ApplyAsync(RetentionClock clock, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        return new RetentionResult(await customers.PurgeAsync(clock.Now - settings.CustomerCards, cancellationToken));
    }
}
