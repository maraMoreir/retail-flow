using RetailFlow.ErpIntegration.Canonical;

namespace RetailFlow.ErpIntegration.Ports;

/// <summary>
/// Segregated ports: four small interfaces instead of one port with seven methods. An
/// adapter implements only what its ERP actually does - Protheus has no IPriceProvider
/// (price comes with the catalog), Sankhya has no IStockProvider.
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

/// <summary>Outbound: idempotent per sale, ordered per store, never awaited by the till.</summary>
public interface ISalesPublisher
{
    Task PublishSalesAsync(IReadOnlyList<Guid> saleIds, CancellationToken cancellationToken = default);
}

/// <summary>An ERP adapter declares what it can do; the ports it implements must agree.</summary>
public interface IErpAdapter
{
    string Name { get; }

    Capabilities.ErpCapabilities Capabilities { get; }
}
