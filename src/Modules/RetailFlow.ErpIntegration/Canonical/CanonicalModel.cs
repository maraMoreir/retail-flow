namespace RetailFlow.ErpIntegration.Canonical;

/// <summary>
/// The format the POS understands. Every strategy delivers data in it; no ERP format
/// gets past this point. Versioned (ADR-0028): additive changes keep the version - new
/// optional fields, like the tax classification - and anything else is a new version,
/// with adapters translating to the version they were written for.
/// </summary>
public static class CanonicalModel
{
    public const int Version = 1;
}

/// <summary>The ERP's tax matrix for a product in the store's state (CST/CSOSN, rates, CFOP).</summary>
public sealed record CanonicalTax(int Origin, string Cfop, string Icms, decimal IcmsRate, decimal FcpRate = 0m, decimal IcmsBaseReduction = 0m, string PisCofins = "Standard");

/// <summary>A product. <paramref name="BundledPrice"/> is for ERPs that ship price inside the catalog (Protheus).</summary>
public sealed record CatalogEntry(string ErpCode, string Description, string? Gtin, string? Ncm, string Unit, string? Cest = null, CanonicalTax? Tax = null, PriceEntry? BundledPrice = null);

/// <summary>
/// A list price. <paramref name="ErpKey"/> is the ERP's own id for the price record, when
/// it has one (SAP's ConditionRecord): it identifies the rule across syncs. Without it the
/// rule is identified by product and start date. Optional, so the canonical version holds.
/// </summary>
public sealed record PriceEntry(string ErpCode, decimal UnitPrice, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo, string? ErpKey = null);

public sealed record StockEntry(string ErpCode, string StoreCode, decimal Available);

/// <summary>
/// A customer, minimised at the boundary (ADR-0027): the ERP's code, the CPF and the name -
/// what a till needs to identify a sale - and nothing else. Address, phone, purchase
/// history and credit stay in the ERP even when it exposes them: there is no field here to
/// put them in, so no adapter can let them through by accident.
/// </summary>
public sealed record CustomerEntry(string ErpCode, string Document, string Name);

/// <summary>A sale as an ERP is told about it - nothing of the POS's internals.</summary>
public sealed record CanonicalSale(
    Guid SaleId,
    string StoreCode,
    DateOnly BusinessDate,
    string Register,
    long Sequence,
    decimal Total,
    IReadOnlyList<CanonicalSale.Line> Lines,
    IReadOnlyList<CanonicalSale.Tender> Tenders)
{
    public sealed record Line(int Number, string ErpCode, decimal Quantity, decimal UnitPrice, decimal Discount, decimal Net);

    public sealed record Tender(string Method, decimal Amount);
}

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
    Customer,
}
