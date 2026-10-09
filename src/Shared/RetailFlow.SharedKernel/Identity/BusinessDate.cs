namespace RetailFlow.SharedKernel.Identity;

/// <summary>
/// The accounting day a transaction belongs to, which is <em>not</em> the wall clock.
/// A sale rung up at 00:30 belongs to the previous business day if the store had not
/// closed yet. Cash reconciliation, the Z report, fiscal reporting and day-level
/// reprocessing all key off this, never off a timestamp.
///
/// It is also the partition key of the transactional tables: partitioning by
/// <c>created_at</c> makes "close the day" a range that straddles partition
/// boundaries, while partitioning by business date makes it exactly one partition.
/// Retrofitting this would mean repartitioning hundreds of millions of rows in a
/// live store, which is why it is a column from day one.
///
/// <see cref="BusinessDate"/> and the raw instant coexist on purpose: this one is the
/// business boundary, the instant is what actually happened and is what an audit uses.
/// </summary>
public readonly record struct BusinessDate : IComparable<BusinessDate>
{
    public DateOnly Value { get; }

    private BusinessDate(DateOnly value) => Value = value;

    public static BusinessDate From(DateOnly value) => new(value);

    /// <summary>
    /// Resolves which business day an instant belongs to. <paramref name="storeLocal"/>
    /// must already be expressed in the store's own time - a chain spanning time zones
    /// cannot resolve this centrally, which is why the conversion is the caller's job.
    /// <paramref name="dayStart"/> is the hour the store's day rolls over, and it is a
    /// per-store parameter, not a constant.
    /// </summary>
    public static BusinessDate Resolve(DateTime storeLocal, TimeOnly dayStart)
    {
        var date = DateOnly.FromDateTime(storeLocal);
        return TimeOnly.FromDateTime(storeLocal) < dayStart
            ? new BusinessDate(date.AddDays(-1))
            : new BusinessDate(date);
    }

    public BusinessDate Next() => new(Value.AddDays(1));

    public BusinessDate Previous() => new(Value.AddDays(-1));

    public int CompareTo(BusinessDate other) => Value.CompareTo(other.Value);

    public static bool operator <(BusinessDate l, BusinessDate r) => l.CompareTo(r) < 0;
    public static bool operator >(BusinessDate l, BusinessDate r) => l.CompareTo(r) > 0;
    public static bool operator <=(BusinessDate l, BusinessDate r) => l.CompareTo(r) <= 0;
    public static bool operator >=(BusinessDate l, BusinessDate r) => l.CompareTo(r) >= 0;

    /// <summary>ISO-8601, so it sorts lexicographically and reads the same everywhere.</summary>
    public override string ToString() => Value.ToString("yyyy-MM-dd");
}
