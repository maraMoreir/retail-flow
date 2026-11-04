namespace RetailFlow.ErpIntegration.Capabilities;

/// <summary>How an ERP delivers one kind of data. Mutually exclusive on purpose.</summary>
public enum SyncMode
{
    None,
    FullSnapshot,
    Delta,
    Push,
}

/// <summary>
/// What an adapter can do, declared rather than discovered. A fixed seven-method port
/// produced NotSupportedException adapters: one ERP ships price with the catalog, another
/// pushes price and exposes no stock. See docs/ADRs/ADR-0024-integracao-erp-por-capacidade.md.
///
/// Resolved once at startup into a concrete pipeline - never checked at call sites.
/// </summary>
public sealed record ErpCapabilities
{
    public SyncMode Catalog { get; init; }

    public SyncMode Pricing { get; init; }

    /// <summary>Price arrives inside the catalog payload instead of on its own.</summary>
    public bool PricingBundledWithCatalog { get; init; }

    public SyncMode Stock { get; init; }

    public SyncMode Customers { get; init; }

    public bool PublishesSales { get; init; }
}
