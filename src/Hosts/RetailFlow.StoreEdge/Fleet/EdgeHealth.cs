namespace RetailFlow.StoreEdge.Fleet;

/// <summary>
/// The store's business SLIs (ADR-0013) as the check-in carries them: its degradation level
/// (ADR-0037), the queue the cloud has not confirmed, the last hour of sale closes and how
/// fresh the shelf price is. The cloud keeps the last one per device for the Admin.
/// </summary>
internal sealed record EdgeHealth(
    int Level,
    long OutboxPending,
    DateTimeOffset? OldestPendingAt,
    int SalesLastHour,
    double? SaleCloseP95Seconds,
    int ContingencyLastHour,
    DateTimeOffset? PriceAppliedAt);

/// <summary>Where the fleet agent gets the health it reports; the composition root wires the real one.</summary>
internal interface IEdgeHealthSource
{
    Task<EdgeHealth> ReadAsync(CancellationToken cancellationToken = default);
}
