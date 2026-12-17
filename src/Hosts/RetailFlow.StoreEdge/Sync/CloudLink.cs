namespace RetailFlow.StoreEdge.Sync;

internal enum CloudLinkState
{
    /// <summary>No cycle has finished yet since the Edge started.</summary>
    Unknown,
    Online,
    Offline,
}

/// <param name="ClockOffset">The cloud's clock minus this one, as of the last answer that carried a Date.</param>
internal sealed record CloudLinkSnapshot(CloudLinkState State, DateTimeOffset? LastContact, DateTimeOffset? LastAttempt, string? Problem, TimeSpan? ClockOffset = null)
{
    /// <summary>
    /// Past this, the store's clock is named as wrong (ADR-0030, "relógio desajustado"): a
    /// price's validity is decided by this clock and the NFC-e's issue time is stamped by it,
    /// and SEFAZ refuses one too far off. Below what SEFAZ tolerates, so the warning comes first.
    /// </summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromMinutes(2);

    public bool ClockSkewed => ClockOffset is { } offset && offset.Duration() > ClockTolerance;
}

/// <summary>
/// Whether the cloud answered the last time <see cref="CloudSyncWorker"/> asked - the one
/// place that knows if there is a network (ADR-0029). It is written by the sync and only
/// read by whoever shows the store's level to people (ADR-0037); selling never consults it,
/// so a missing cloud cannot stop a sale or push the NFC-e into contingency.
///
/// The catalog pull is the probe: it runs every cycle, unlike the push, which stays quiet
/// when the outbox is empty.
/// </summary>
internal sealed class CloudLink(TimeProvider time)
{
    private readonly Lock _gate = new();
    private CloudLinkSnapshot _current = new(CloudLinkState.Unknown, null, null, null);

    public CloudLinkSnapshot Current
    {
        get
        {
            lock (_gate) return _current;
        }
    }

    /// <param name="cloudTime">The answer's Date header: the cloud's clock, to the second - enough to see a store minutes off.</param>
    public void Answered(DateTimeOffset? cloudTime = null)
    {
        var now = time.GetUtcNow();
        lock (_gate) _current = new CloudLinkSnapshot(CloudLinkState.Online, now, now, null, cloudTime is { } at ? at - now : _current.ClockOffset);
    }

    /// <param name="problem">A short code for the log and the screen: <c>unreachable</c>, <c>http_502</c>...</param>
    public void Failed(string problem)
    {
        var now = time.GetUtcNow();
        lock (_gate) _current = _current with { State = CloudLinkState.Offline, LastAttempt = now, Problem = problem };
    }
}
