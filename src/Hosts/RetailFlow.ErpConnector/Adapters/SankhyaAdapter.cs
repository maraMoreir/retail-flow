using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Capabilities;
using RetailFlow.ErpIntegration.Ports;

namespace RetailFlow.ErpConnector.Adapters;

/// <summary>
/// Sankhya by file over SFTP. Catalog by full file; price pushed by the ERP (the
/// provider reads what the push endpoint received); no stock port at all - Sankhya
/// does not expose stock.
/// </summary>
internal sealed class SankhyaAdapter : IErpAdapter, ICatalogProvider, IPriceProvider, ISalesPublisher
{
    public string Name => "Sankhya";

    public ErpCapabilities Capabilities { get; } = new()
    {
        Catalog = SyncMode.FullSnapshot,
        Pricing = SyncMode.Push,
        Stock = SyncMode.None,
        PublishesSales = true,
    };

    public Task<Page<CatalogEntry>> GetCatalogAsync(string? watermark, CancellationToken cancellationToken = default) =>
        throw Pending.Phase4("Sankhya catalog (SFTP file)");

    public Task<Page<PriceEntry>> GetPricesAsync(string? watermark, CancellationToken cancellationToken = default) =>
        throw Pending.Phase4("Sankhya prices (pushed payloads)");

    public Task PublishSalesAsync(IReadOnlyList<Guid> saleIds, CancellationToken cancellationToken = default) =>
        throw Pending.Phase4("Sankhya sales (SFTP file)");
}
