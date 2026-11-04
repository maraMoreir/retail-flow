using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Coordination.Partitioning;

/// <summary>
/// A block of fiscal document numbers leased from the cloud to one device.
///
/// This is the first pillar made concrete. Fiscal numbering is sequential per
/// store/model/series and does not tolerate split-brain: two emitters believing they
/// own the same range produce a duplicate invoice, which is a tax problem rather than
/// a bug. The tempting fix is coordination - elect a replacement, take a lock, run
/// consensus - and coordination is exactly what fails under a flaky store LAN.
///
/// So the resource is partitioned instead. Each <see cref="DeviceId"/> gets a disjoint
/// block, which makes collision impossible by construction: there is nothing shared to
/// contend over, regardless of who is alive or who thinks it is the leader.
///
/// See docs/ADRs/ADR-0006-fiscal-contexto-isolado.md.
/// </summary>
public sealed class NumberRange
{
    /// <summary>NFC-e is model 65, NF-e is model 55.</summary>
    public int Model { get; }

    public int Series { get; }

    public DeviceId Device { get; }

    public long Start { get; }

    public long End { get; }

    /// <summary>Next number to hand out. Equals <c>End + 1</c> once spent.</summary>
    public long Next { get; private set; }

    public NumberRange(DeviceId device, int model, int series, long start, long end, long next)
    {
        if (model is not (55 or 65))
        {
            throw new ArgumentOutOfRangeException(nameof(model), model, "Model must be 55 (NF-e) or 65 (NFC-e).");
        }

        if (series <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(series), series, "Series must be positive.");
        }

        if (start <= 0 || end < start)
        {
            throw new ArgumentOutOfRangeException(nameof(end), end, "Range must be positive and non-descending.");
        }

        if (next < start || next > end + 1)
        {
            throw new ArgumentOutOfRangeException(nameof(next), next, "Next must sit inside the range, or one past its end.");
        }

        Device = device;
        Model = model;
        Series = series;
        Start = start;
        End = end;
        Next = next;
    }

    public static NumberRange Lease(DeviceId device, int model, int series, long start, long end) =>
        new(device, model, series, start, end, start);

    public bool IsExhausted => Next > End;

    public long Remaining => IsExhausted ? 0 : End - Next + 1;

    /// <summary>
    /// Hands out the next number. Not thread-safe on purpose: a range belongs to one
    /// device, and serialising within that device is the caller's job - there is no
    /// cross-device contention to protect against.
    /// </summary>
    public long Take()
    {
        if (IsExhausted)
        {
            throw new InvalidOperationException(
                $"Range {Start}-{End} for device {Device} (model {Model}, series {Series}) is exhausted.");
        }

        return Next++;
    }

    /// <summary>
    /// Whether two ranges could ever hand out the same number. Ranges for different
    /// devices are disjoint by definition, which is the whole point - the only way to
    /// overlap is to lease badly within the same device, model and series.
    /// </summary>
    public bool Overlaps(NumberRange other)
    {
        ArgumentNullException.ThrowIfNull(other);

        if (Device != other.Device || Model != other.Model || Series != other.Series)
        {
            return false;
        }

        return Start <= other.End && other.Start <= End;
    }

    /// <summary>
    /// Numbers granted but never used - a device swapped out, a series changed, a store
    /// closed. They cannot simply be dropped: unexplained gaps in fiscal numbering have
    /// to be formally voided, so the caller reports this range to the invalidation flow.
    /// </summary>
    public (long From, long To)? UnusedTail() => IsExhausted ? null : (Next, End);
}
