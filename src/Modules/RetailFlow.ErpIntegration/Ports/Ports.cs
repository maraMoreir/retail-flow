using RetailFlow.ErpIntegration.Canonical;

namespace RetailFlow.ErpIntegration.Ports;

/// <summary>
/// Segregated ports: small interfaces instead of one port with seven methods. An adapter
/// implements only what its ERP actually does - Protheus has no IPriceProvider (price
/// comes with the catalog), Sankhya has no IStockProvider.
/// </summary>
public interface ICatalogProvider
{
    Task<Page<CatalogEntry>> GetCatalogAsync(string? watermark, CancellationToken cancellationToken = default);
}

public interface IPriceProvider
{
    Task<Page<PriceEntry>> GetPricesAsync(string? watermark, CancellationToken cancellationToken = default);
}

public interface IStockProvider
{
    Task<Page<StockEntry>> GetStockAsync(string? watermark, CancellationToken cancellationToken = default);
}

/// <summary>Customers by delta (ADR-0027): the cloud keeps a minimal replica the stores query one by one.</summary>
public interface ICustomerProvider
{
    Task<Page<CustomerEntry>> GetCustomersAsync(string? watermark, CancellationToken cancellationToken = default);
}

/// <summary>Outbound: idempotent per sale (the ERP must accept the same sale twice as once), never awaited by the till.</summary>
public interface ISalesPublisher
{
    Task<SalePublication> PublishSaleAsync(CanonicalSale sale, CancellationToken cancellationToken = default);
}

/// <summary>What the ERP said about a sale it was sent.</summary>
public sealed record SalePublication(bool Accepted, string? ErpDocument, string? Reason)
{
    public static SalePublication Ok(string? document) => new(true, document, null);

    public static SalePublication Refused(string reason) => new(false, null, reason);
}

/// <summary>Optional: the ERP can list what it registered for a day - what the daily reconciliation compares against.</summary>
public interface ISalesRegistry
{
    Task<IReadOnlyList<Guid>> RegisteredSalesAsync(DateOnly businessDate, CancellationToken cancellationToken = default);
}

/// <summary>An ERP adapter declares what it can do; the ports it implements must agree.</summary>
public interface IErpAdapter
{
    string Name { get; }

    Capabilities.ErpCapabilities Capabilities { get; }
}
