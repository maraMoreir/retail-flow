
namespace RetailFlow.ErpIntegration.Ports;

/// <summary>One page of a sync, with the watermark to resume from.</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextWatermark)
{
    public bool IsLast => NextWatermark is null;
}

public sealed record CatalogEntry(string ErpCode, string Description, string? Gtin, string? Ncm, string Unit);
public sealed record PriceEntry(string ErpCode, decimal UnitPrice, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo);
public sealed record StockEntry(string ErpCode, string StoreCode, decimal Available);

/// <summary>Segregated ports: an adapter implements only what its ERP actually does.</summary>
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
    Task<Page<StockEntry>> GetStockAsync(string storeCode, CancellationToken cancellationToken = default);
}

/// <summary>Outbound: idempotent per sale, ordered per store, never awaited by the till.</summary>
public interface ISalesPublisher
{
    Task PublishSalesAsync(IReadOnlyList<Guid> saleIds, CancellationToken cancellationToken = default);
}
