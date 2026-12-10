namespace RetailFlow.StoreEdge.Storage;

/// <summary>How much room the store's database volume has left.</summary>
internal enum DiskState
{
    Ok,

    /// <summary>Still selling; the till shows the warning so someone acts before it matters.</summary>
    Low,

    /// <summary>No new charge or sale: refused up front, never half-written by a full disk.</summary>
    Critical,
}

/// <summary>
/// The two lines (ADR-0030, "disco quase cheio"). A sale is a few KB, so the refusal line
/// still leaves room for what is already under way - a retry, a closing, the outbox.
/// </summary>
internal sealed record DiskSettings(long WarnBelowBytes = 2L * 1024 * 1024 * 1024, long RefuseBelowBytes = 256L * 1024 * 1024);

/// <summary>Free bytes where the database lives; null when the volume cannot be read.</summary>
internal interface IFreeSpace
{
    long? FreeBytes();
}

internal sealed class VolumeFreeSpace(string databasePath) : IFreeSpace
{
    public long? FreeBytes()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(databasePath));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}

/// <summary>
/// Degrades predictably instead of failing at random: warns first, then refuses new
/// charges and sales with a reason the till can say. An unreadable volume is treated as Ok -
/// a broken probe must not stop a store that has room.
/// </summary>
internal sealed class DiskSpace(IFreeSpace probe, DiskSettings settings)
{
    public const string Full = "storage.full";

    public (DiskState State, long? FreeBytes) Check()
    {
        var free = probe.FreeBytes();
        var state = free switch
        {
            null => DiskState.Ok,
            var f when f < settings.RefuseBelowBytes => DiskState.Critical,
            var f when f < settings.WarnBelowBytes => DiskState.Low,
            _ => DiskState.Ok,
        };
        return (state, free);
    }

    public bool Refuses => Check().State == DiskState.Critical;

    public static IResult Refusal() => Results.Problem(statusCode: StatusCodes.Status507InsufficientStorage, title: Full,
        detail: "The store server's disk is almost full: no new charge or sale until space is freed.");
}
