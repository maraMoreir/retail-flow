using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Ports;

namespace RetailFlow.ErpIntegration.Capabilities;

/// <summary>One entity and how it is synced.</summary>
public sealed record SyncStep(SyncEntity Entity, SyncMode Mode);

/// <summary>The concrete pipeline for one client, built once at startup.</summary>
public sealed record SyncPipeline(string Adapter, IReadOnlyList<SyncStep> Steps, bool PublishesSales);

/// <summary>
/// Reads the capabilities an adapter declares and builds its pipeline - once, at startup.
/// After that there is no capability <c>if</c> anywhere in the code.
///
/// It also refuses to start when declaration and implementation disagree: an adapter
/// that declares delta pricing but does not implement IPriceProvider fails here, at
/// boot, instead of in the middle of a sync.
/// </summary>
public static class CapabilityResolver
{
    public static SyncPipeline Resolve(IErpAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        var caps = adapter.Capabilities;
        var steps = new List<SyncStep>();

        Add(SyncEntity.Catalog, caps.Catalog, adapter is ICatalogProvider);

        if (caps.PricingBundledWithCatalog)
        {
            if (caps.Pricing != SyncMode.None || adapter is IPriceProvider)
            {
                throw Mismatch(adapter, "price is declared bundled with the catalog, so it has no port or mode of its own");
            }
        }
        else
        {
            Add(SyncEntity.Price, caps.Pricing, adapter is IPriceProvider);
        }

        Add(SyncEntity.Stock, caps.Stock, adapter is IStockProvider);
        Add(SyncEntity.Customer, caps.Customers, adapter is ICustomerProvider);

        if (caps.PublishesSales != adapter is ISalesPublisher)
        {
            throw Mismatch(adapter, $"PublishesSales is {caps.PublishesSales} but ISalesPublisher {Implemented(adapter is ISalesPublisher)}");
        }

        return new SyncPipeline(adapter.Name, steps, caps.PublishesSales);

        void Add(SyncEntity entity, SyncMode mode, bool implemented)
        {
            if ((mode != SyncMode.None) != implemented)
            {
                throw Mismatch(adapter, $"{entity} is declared {mode} but its port {Implemented(implemented)}");
            }

            if (mode != SyncMode.None)
            {
                steps.Add(new SyncStep(entity, mode));
            }
        }
    }

    private static string Implemented(bool implemented) => implemented ? "is implemented" : "is not implemented";

    private static InvalidOperationException Mismatch(IErpAdapter adapter, string detail) =>
        new($"ERP adapter {adapter.Name}: {detail}.");
}
