using System.Collections.Concurrent;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.StoreEdge.Catalog;

/// <summary>A price with its validity, as replicated from the ERP.</summary>
internal sealed record ReplicatedPrice(ProductCode Product, decimal UnitPrice, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo)
{
    public bool IsValidAt(DateTimeOffset at) => at >= ValidFrom && (ValidTo is null || at < ValidTo);
}

/// <summary>
/// C4 "Catalog &amp; Price Replica" (SQLite + memory): catalog, price and stock with
/// validity. Never the source of truth - the ERP is. It answers "what does this cost
/// right now" without leaving the store.
/// </summary>
internal interface ICatalogPriceReplica
{
    ReplicatedPrice? PriceAt(ProductCode product, DateTimeOffset at);

    void Apply(IEnumerable<ReplicatedPrice> prices);
}

/// <summary>
/// The in-memory half. Several validity windows per product, so a price scheduled for
/// midnight takes effect at midnight without waiting for a sync. The SQLite half (warm
/// start after a reboot without the link) lands with the catalog delta pull (Fase 2).
/// </summary>
internal sealed class InMemoryCatalogPriceReplica : ICatalogPriceReplica
{
    private readonly ConcurrentDictionary<ProductCode, ReplicatedPrice[]> _prices = new();

    public ReplicatedPrice? PriceAt(ProductCode product, DateTimeOffset at) =>
        _prices.TryGetValue(product, out var windows)
            ? windows.Where(p => p.IsValidAt(at)).MaxBy(p => p.ValidFrom)
            : null;

    public void Apply(IEnumerable<ReplicatedPrice> prices)
    {
        ArgumentNullException.ThrowIfNull(prices);
        foreach (var group in prices.GroupBy(p => p.Product))
        {
            _prices.AddOrUpdate(
                group.Key,
                _ => [.. group],
                (_, existing) => [.. existing.Where(e => group.All(n => n.ValidFrom != e.ValidFrom)), .. group]);
        }
    }
}
