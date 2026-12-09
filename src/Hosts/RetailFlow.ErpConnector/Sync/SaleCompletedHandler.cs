using RetailFlow.Contracts.Sales;
using RetailFlow.ErpConnector.Storage;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Divergences;
using RetailFlow.ErpIntegration.Ports;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.ErpConnector.Sync;

/// <summary>
/// Tells the customer's ERP about each completed sale (C4: RabbitMQ → ERP Connector).
/// Never awaited by the till: the sale is already final when this runs.
/// <list type="bullet">
/// <item>already published → nothing (the broker redelivers; the ERP must not see it twice);</item>
/// <item>the ERP refuses it → a divergence with owner and deadline, not a retry loop;</item>
/// <item>the ERP is down → the exception reaches Wolverine, which retries with backoff.</item>
/// </list>
/// </summary>
public static class SaleCompletedHandler
{
    public static async Task Handle(SaleCompletedV1 sale, ErpClients clients, ErpStore store, TimeProvider time, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentNullException.ThrowIfNull(clients);
        ArgumentNullException.ThrowIfNull(store);
        var tenant = TenantId.From(sale.TenantId);

        if (clients.For(tenant) is not { Adapter: ISalesPublisher publisher } client) return; // this ERP takes no sales
        if (await store.WasPublishedAsync(tenant, sale.SaleId, cancellationToken)) return;

        var canonical = new CanonicalSale(
            sale.SaleId, sale.StoreId.ToString(), sale.BusinessDate, sale.RegisterId, sale.Sequence, sale.Net,
            [.. sale.Lines.Select(l => new CanonicalSale.Line(l.Number, l.ProductCode, l.Quantity, l.UnitPrice, l.Discount, l.Net))],
            [.. sale.Tenders.Select(t => new CanonicalSale.Tender(t.Method, t.Amount))]);

        var verdict = await publisher.PublishSaleAsync(canonical, cancellationToken);
        if (verdict.Accepted)
        {
            await store.RecordPublishedAsync(tenant, sale.SaleId, sale.BusinessDate, client.Adapter.Name, verdict.ErpDocument, cancellationToken);
            return;
        }

        await store.EnqueueAsync(
        [
            new Divergence(Guid.CreateVersion7(), tenant, DivergenceKind.RejectedByErp, sale.SaleId.ToString(),
                $"{client.Adapter.Name} refused sale {sale.StoreId}/{sale.BusinessDate:yyyy-MM-dd}/{sale.RegisterId}/{sale.Sequence}: {verdict.Reason}",
                client.DivergenceOwner, time.GetUtcNow() + Divergence.DefaultDeadline),
        ], cancellationToken);
    }
}
