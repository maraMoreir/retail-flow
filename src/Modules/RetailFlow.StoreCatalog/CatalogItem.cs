namespace RetailFlow.StoreCatalog;

/// <summary>
/// A product as replicated from the customer's ERP. Read-only by design: the POS never
/// registers or edits a product - the ERP owns the catalog
/// (docs/ADRs/ADR-0020-escopo-pdv-multi-erp.md). The ERP code is kept because an
/// explicit De-Para, never inference by name, is what maps it to the internal id.
/// </summary>
public sealed record CatalogItem(
    string Sku,
    string ErpCode,
    string Description,
    string? Gtin,
    string? Ncm,
    string? Cest,
    string Unit,
    DateTimeOffset ReplicatedAt);
