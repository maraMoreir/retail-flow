using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Sync;

namespace RetailFlow.StoreEdge.LocalApi;

internal sealed record CloudStatus(string State, DateTimeOffset? LastContact, DateTimeOffset? LastAttempt, string? Problem, double? ClockOffsetSeconds = null);

internal sealed record OutboxStatus(long Pending, DateTimeOffset? OldestAt);

internal sealed record DiskStatus(string State, long? FreeBytes);

/// <summary>
/// The store's degradation level (ADR-0037) as the till shows it: 0 everything up, 1 the
/// cloud out of reach, 2 SEFAZ out (NFC-e in contingency). Both at once answer 2 with both
/// conditions named. Level 3 - this Edge down - is what the till concludes when this route
/// does not answer at all. A disk running out is a condition of its own, named before it
/// stops anything (ADR-0030).
/// </summary>
internal sealed record StoreStatusResponse(int Level, IReadOnlyList<string> Conditions, CloudStatus Cloud, bool SefazContingency, OutboxStatus Outbox, DiskStatus? Disk = null);

internal static class StoreStatus
{
    public const string CloudUnreachable = "cloud_unreachable";
    public const string SefazContingency = "sefaz_contingency";
    public const string ClockSkew = "clock_skew";
    public const string DiskLow = "disk_low";
    public const string DiskFull = "disk_full";

    /// <summary>SEFAZ out outranks the cloud out: it changes what the receipt is.</summary>
    public static int Level(CloudLinkState cloud, bool inContingency) => inContingency ? 2 : cloud == CloudLinkState.Offline ? 1 : 0;

    /// <summary>
    /// Read-only and cheap: the till polls it. Nothing that sells reads this - a sale behaves
    /// the same at every level, which is the point of the levels.
    /// </summary>
    public static async Task<IResult> GetAsync(CloudLink link, ContingencyController contingency, LocalOutbox outbox, DiskSpace disk, CancellationToken ct)
    {
        var cloud = link.Current;
        var inContingency = contingency.Current == EmissionType.OfflineContingency;

        var conditions = new List<string>();
        if (cloud.State == CloudLinkState.Offline) conditions.Add(CloudUnreachable);
        if (inContingency) conditions.Add(SefazContingency);
        if (cloud.ClockSkewed) conditions.Add(ClockSkew);
        var (diskState, free) = disk.Check();
        if (diskState == DiskState.Low) conditions.Add(DiskLow);
        if (diskState == DiskState.Critical) conditions.Add(DiskFull);
        var level = Level(cloud.State, inContingency);

        return Results.Ok(new StoreStatusResponse(
            level,
            conditions,
            new CloudStatus(cloud.State.ToString().ToLowerInvariant(), cloud.LastContact, cloud.LastAttempt, cloud.Problem, cloud.ClockOffset?.TotalSeconds),
            inContingency,
            new OutboxStatus(await outbox.PendingCountAsync(ct), await outbox.OldestPendingAtAsync(ct)),
            new DiskStatus(diskState.ToString().ToLowerInvariant(), free)));
    }
}
