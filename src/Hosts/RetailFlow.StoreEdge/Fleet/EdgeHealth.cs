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

/// <summary>A card charge the store owes back and could not refund by itself, as the check-in carries it (ADR-0016).</summary>
internal sealed record OwedReversal(
    string ConcentratorId, string AcquirerNsu, string? AuthorizationCode, string Method, decimal Amount, DateTimeOffset AuthorizedAt, string? Problem);

/// <summary>
/// The store's owed card reversals for the cloud's exception queue, and the ones the back office
/// concluded, which the store must stop retrying. The composition root wires the TEF one.
/// </summary>
internal interface IOwedReversals
{
    Task<IReadOnlyList<OwedReversal>> OwedAsync(CancellationToken cancellationToken = default);

    Task StopAsync(IReadOnlyCollection<string> concentratorIds, CancellationToken cancellationToken = default);
}
