namespace RetailFlow.ErpIntegration.Canonical;

/// <summary>
/// The format the POS understands. Every strategy delivers data in it; no ERP format
/// gets past this point. Versioned (ADR-0028): a change that is not additive is a new
/// version, and adapters translate to the version they were written for.
/// </summary>
public static class CanonicalModel
{
    public const int Version = 1;
}

public sealed record CatalogEntry(string ErpCode, string Description, string? Gtin, string? Ncm, string Unit);

public sealed record PriceEntry(string ErpCode, decimal UnitPrice, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo);

public sealed record StockEntry(string ErpCode, string StoreCode, decimal Available);

/// <summary>
/// One page of a sync. <paramref name="Watermark"/> is the position after this page -
/// saved per page, so a delta that dies halfway resumes where it stopped.
/// </summary>
public sealed record Page<T>(IReadOnlyList<T> Items, string? Watermark, bool IsLast);

public enum SyncEntity
{
    Catalog,
    Price,
    Stock,
}
