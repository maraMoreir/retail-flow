namespace RetailFlow.StoreEdge.Storage;

/// <summary>
/// The point before which everything the store enqueued has reached the cloud. The outbox
/// is FIFO, so one instant says it: the oldest message still unsettled. Data whose cloud
/// copy is behind that point may leave the store; data after it may not, whatever its age.
/// </summary>
internal interface ISyncHorizon
{
    /// <returns>When the oldest unsettled message was enqueued, or null when nothing is waiting.</returns>
    Task<DateTimeOffset?> OldestUnsettledAsync(CancellationToken cancellationToken = default);
}

/// <param name="Now">The time of this pass.</param>
/// <param name="SyncedBefore">Everything enqueued before this instant is in the cloud.</param>
internal sealed record RetentionClock(DateTimeOffset Now, DateTimeOffset SyncedBefore);

/// <param name="Purged">Rows that left the store.</param>
/// <param name="Alert">Something a person must look at - retention never fixes it by deleting.</param>
internal sealed record RetentionResult(int Purged, string? Alert = null);

/// <summary>
/// One category of ADR-0027's table, purged by the component that owns its tables - the
/// prefix boundary holds here too. Each category has its own rule; there is no single
/// "older than N days" for the whole file, because that rule loses sales.
/// </summary>
internal interface IEdgeRetention
{
    string Category { get; }

    Task<RetentionResult> ApplyAsync(RetentionClock clock, CancellationToken cancellationToken = default);
}

/// <summary>How long each category stays once its own condition is met.</summary>
internal sealed class RetentionSettings
{
    /// <summary>Customer cards no sale came for (ADR-0027: "expurgo agressivo").</summary>
    public TimeSpan CustomerCards { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Confirmed outbox messages, kept a little for diagnosis. Unconfirmed and rejected ones never go by age.</summary>
    public TimeSpan ConfirmedMessages { get; init; } = TimeSpan.FromDays(7);

    /// <summary>An unconfirmed message older than this raises an alert - never a purge.</summary>
    public TimeSpan StalledOutbox { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Authorised NFC-e XML once the cloud archive holds it: the store keeps a reprint window.</summary>
    public TimeSpan ArchivedFiscal { get; init; } = TimeSpan.FromDays(30);

    /// <summary>Sales once their day reached the cloud: long enough for any return or exchange at the counter.</summary>
    public TimeSpan Transactions { get; init; } = TimeSpan.FromDays(90);
}
