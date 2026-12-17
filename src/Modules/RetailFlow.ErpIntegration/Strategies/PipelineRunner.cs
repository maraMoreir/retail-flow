using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Capabilities;
using RetailFlow.ErpIntegration.Ports;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.ErpIntegration.Strategies;

/// <summary>Where each entity's canonical data goes once it leaves the adapter.</summary>
public sealed record ReplicaSinks(
    IReplicaSink<CatalogEntry> Catalog, IReplicaSink<PriceEntry> Prices, IReplicaSink<StockEntry> Stock, IReplicaSink<CustomerEntry> Customers);

/// <summary>
/// Runs a resolved pipeline once: each pull step with its strategy, against its port. Push
/// steps have nothing to run - the ERP delivers through the push endpoint. The adapter was
/// checked against its declaration at startup (<see cref="CapabilityResolver"/>), so the
/// casts below cannot fail at run time.
///
/// One step failing does not stop the others: a catalog the ERP cannot serve today is no
/// reason to keep yesterday's prices.
/// </summary>
public sealed class PipelineRunner(IWatermarkStore watermarks)
{
    public async Task<IReadOnlyList<(SyncStep Step, SyncOutcome? Outcome, Exception? Error)>> RunAsync(
        TenantId client, IErpAdapter adapter, SyncPipeline pipeline, ReplicaSinks sinks, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(sinks);

        var results = new List<(SyncStep, SyncOutcome?, Exception?)>();
        foreach (var step in pipeline.Steps.Where(s => s.Mode != SyncMode.Push))
        {
            try
            {
                var outcome = step.Entity switch
                {
                    SyncEntity.Catalog => await Run(client, step, ((ICatalogProvider)adapter).GetCatalogAsync, sinks.Catalog, cancellationToken),
                    SyncEntity.Price => await Run(client, step, ((IPriceProvider)adapter).GetPricesAsync, sinks.Prices, cancellationToken),
                    SyncEntity.Stock => await Run(client, step, ((IStockProvider)adapter).GetStockAsync, sinks.Stock, cancellationToken),
                    SyncEntity.Customer => await Run(client, step, ((ICustomerProvider)adapter).GetCustomersAsync, sinks.Customers, cancellationToken),
                    _ => throw new InvalidOperationException($"Unknown entity {step.Entity}."),
                };
                results.Add((step, outcome, null));
            }
            // An ERP too slow to answer fails its step, like any other failure: HttpClient's
            // timeout surfaces as a cancellation too, and only our own shutdown is one.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                results.Add((step, null, ex));
            }
        }

        return results;
    }

    private Task<SyncOutcome> Run<T>(
        TenantId client, SyncStep step, Func<string?, CancellationToken, Task<Page<T>>> fetch, IReplicaSink<T> sink, CancellationToken cancellationToken) =>
        step.Mode == SyncMode.FullSnapshot
            ? new FullSnapshotStrategy<T>((w, ct) => fetch(w, ct), sink).RunAsync(client, step.Entity, cancellationToken)
            : new DeltaStrategy<T>((w, ct) => fetch(w, ct), sink, watermarks).RunAsync(client, step.Entity, cancellationToken);
}
