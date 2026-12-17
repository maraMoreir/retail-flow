namespace RetailFlow.Contracts.Catalog;

/// <summary>
/// The ERP changed products or prices. Published by the ERP Connector after translating
/// the ERP's format into the canonical model and its codes through the De-Para; consumed
/// by the catalog replica, which feeds the stores. No ERP format crosses this line.
///
/// <paramref name="ReadAt"/> is when the connector read this from the ERP. Delivery order
/// is not promised (retries, parallel consumers), so the replica keeps, per product and per
/// price, the newest reading - an older one arriving late changes nothing. Null in events
/// from before the field existed: applied as they always were.
/// </summary>
public sealed record CatalogChangedV1(
    Guid EventId,
    Guid TenantId,
    string Source,
    IReadOnlyList<CatalogChangedV1.Product> Products,
    IReadOnlyList<CatalogChangedV1.Price> Prices,
    DateTimeOffset? ReadAt = null) : IIntegrationEvent
{
    /// <summary>Tax classification as the ERP's tax matrix defines it for the store's state.</summary>
    public sealed record Tax(
        int Origin, string Cfop, string Icms, decimal IcmsRate, decimal FcpRate, decimal IcmsBaseReduction, string PisCofins);

    public sealed record Product(Guid ProductId, string Code, string Description, string? Gtin, string? Ncm, string? Cest, string Unit, Tax? Tax);

    public sealed record Price(string RuleId, string Code, decimal UnitPrice, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo);
}

/// <summary>
/// A full snapshot from <paramref name="Source"/> finished: whatever the replica holds from
/// that source and the snapshot did not touch is gone from the ERP.
/// </summary>
public sealed record CatalogSnapshotCompletedV1(Guid EventId, Guid TenantId, string Source, DateTimeOffset StartedAt) : IIntegrationEvent;

/// <summary>
/// A full snapshot of <paramref name="Source"/>'s prices finished, and these are every rule
/// it holds: a price the ERP deleted or ended is not in the list, and leaves the stores.
/// The list, not a time window, decides - so it does not matter whether this arrives before
/// or after the last <see cref="CatalogChangedV1"/> of the same snapshot.
/// </summary>
public sealed record PriceSnapshotCompletedV1(Guid EventId, Guid TenantId, string Source, IReadOnlyList<string> RuleIds) : IIntegrationEvent;
