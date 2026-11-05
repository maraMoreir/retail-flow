using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Capabilities;
using RetailFlow.ErpIntegration.Ports;

namespace RetailFlow.ErpConnector.Adapters;

/// <summary>
/// Protheus over REST and SOAP. Price arrives inside the catalog, so there is no
/// IPriceProvider - and no NotSupportedException standing in for one. Stock only by full load.
/// </summary>
internal sealed class ProtheusAdapter : IErpAdapter, ICatalogProvider, IStockProvider, ISalesPublisher
{
    public string Name => "Protheus";

    public ErpCapabilities Capabilities { get; } = new()
    {
        Catalog = SyncMode.Delta,
        PricingBundledWithCatalog = true,
        Stock = SyncMode.FullSnapshot,
        PublishesSales = true,
    };

    public Task<Page<CatalogEntry>> GetCatalogAsync(string? watermark, CancellationToken cancellationToken = default) =>
        throw Pending.Phase4("Protheus catalog with embedded price (REST)");

    public Task<Page<StockEntry>> GetStockAsync(string? watermark, CancellationToken cancellationToken = default) =>
        throw Pending.Phase4("Protheus stock (SOAP, full load)");

    public Task PublishSalesAsync(IReadOnlyList<Guid> saleIds, CancellationToken cancellationToken = default) =>
        throw Pending.Phase4("Protheus sales (REST)");
}
