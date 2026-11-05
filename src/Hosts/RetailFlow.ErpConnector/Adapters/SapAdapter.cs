using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Capabilities;
using RetailFlow.ErpIntegration.Ports;

namespace RetailFlow.ErpConnector.Adapters;

/// <summary>SAP over REST and IDoc. Implements all four ports, all by delta.</summary>
internal sealed class SapAdapter : IErpAdapter, ICatalogProvider, IPriceProvider, IStockProvider, ISalesPublisher
{
    public string Name => "SAP";

    public ErpCapabilities Capabilities { get; } = new()
    {
        Catalog = SyncMode.Delta,
        Pricing = SyncMode.Delta,
        Stock = SyncMode.Delta,
        PublishesSales = true,
    };

    public Task<Page<CatalogEntry>> GetCatalogAsync(string? watermark, CancellationToken cancellationToken = default) =>
        throw Pending.Phase4("SAP catalog (REST, MATMAS delta)");

    public Task<Page<PriceEntry>> GetPricesAsync(string? watermark, CancellationToken cancellationToken = default) =>
        throw Pending.Phase4("SAP prices (condition records, delta)");

    public Task<Page<StockEntry>> GetStockAsync(string? watermark, CancellationToken cancellationToken = default) =>
        throw Pending.Phase4("SAP stock (delta)");

    public Task PublishSalesAsync(IReadOnlyList<Guid> saleIds, CancellationToken cancellationToken = default) =>
        throw Pending.Phase4("SAP sales (IDoc)");
}

internal static class Pending
{
    public static NotImplementedException Phase4(string what) =>
        new($"{what}: lands in Fase 4 (docs/CRONOGRAMA.md).");
}
