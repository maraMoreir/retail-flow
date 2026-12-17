using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Fleet;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Sync;
using RetailFlow.StoreEdge.Telemetry;
using RetailFlow.Telemetry;

namespace RetailFlow.StoreEdge.LocalApi;

/// <summary>The health the fleet agent reports, read from the same places the till's level comes from.</summary>
internal sealed class EdgeHealthReader(CloudLink link, ContingencyController contingency, LocalOutbox outbox, RecentSales recent) : IEdgeHealthSource
{
    public async Task<EdgeHealth> ReadAsync(CancellationToken cancellationToken = default)
    {
        var (sales, p95, inContingency) = recent.LastHour();
        return new EdgeHealth(
            StoreStatus.Level(link.Current.State, contingency.Current == EmissionType.OfflineContingency),
            await outbox.PendingCountAsync(cancellationToken),
            await outbox.OldestPendingAtAsync(cancellationToken),
            sales,
            p95,
            inContingency,
            BusinessMetrics.CatalogAppliedAt);
    }
}
