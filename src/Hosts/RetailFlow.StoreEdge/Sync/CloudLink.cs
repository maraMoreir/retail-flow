namespace RetailFlow.StoreEdge.Sync;

internal enum CloudLinkState
{
    /// <summary>No cycle has finished yet since the Edge started.</summary>
    Unknown,
    Online,
    Offline,
}

internal sealed record CloudLinkSnapshot(CloudLinkState State, DateTimeOffset? LastContact, DateTimeOffset? LastAttempt, string? Problem);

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

    public void Answered()
    {
        var now = time.GetUtcNow();
        lock (_gate) _current = new CloudLinkSnapshot(CloudLinkState.Online, now, now, null);
    }

    /// <param name="problem">A short code for the log and the screen: <c>unreachable</c>, <c>http_502</c>...</param>
    public void Failed(string problem)
    {
        var now = time.GetUtcNow();
        lock (_gate) _current = _current with { State = CloudLinkState.Offline, LastAttempt = now, Problem = problem };
    }
}
