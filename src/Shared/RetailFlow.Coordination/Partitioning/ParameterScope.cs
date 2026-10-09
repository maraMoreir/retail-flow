using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Coordination.Partitioning;

/// <summary>
/// How specific a parameter value is. Resolution walks from the most specific match to
/// the least, and the first hit wins - no coordination, no lookup service, just a pure
/// function over the values a device already has.
/// </summary>
public enum ScopeLevel
{
    Network = 0,
    Region = 1,
    Store = 2,
    Device = 3,
}

/// <summary>
/// Where a parameter value applies. Chain: network to region to store to device.
///
/// Without this every parameter becomes a column on the store table, and the first
/// request to configure something per region turns into a migration.
///
/// Note what is deliberately <em>absent</em>: the state (UF). Fiscal rules - the NFC-e
/// cancellation window, the contingency transmission deadline, ICMS treatment - are
/// scoped by state, and a commercial region can span several of them. Hanging fiscal
/// rules off this hierarchy models it wrongly and breaks on the first interstate chain,
/// so that axis is independent and lives beside this one rather than inside it.
/// </summary>
public readonly record struct ParameterScope
{
    public ScopeLevel Level { get; }

    public Guid? RegionId { get; }

    public StoreId? Store { get; }

    public DeviceId? Device { get; }

    private ParameterScope(ScopeLevel level, Guid? regionId, StoreId? store, DeviceId? device)
    {
        Level = level;
        RegionId = regionId;
        Store = store;
        Device = device;
    }

    public static ParameterScope Network() => new(ScopeLevel.Network, null, null, null);

    public static ParameterScope Region(Guid regionId) => new(ScopeLevel.Region, regionId, null, null);

    public static ParameterScope ForStore(StoreId store) => new(ScopeLevel.Store, null, store, null);

    public static ParameterScope ForDevice(DeviceId device) => new(ScopeLevel.Device, null, null, device);

    /// <summary>
    /// Whether this scope covers the given device, sitting in the given store, in the
    /// given region.
    /// </summary>
    public bool Covers(Guid? regionId, StoreId store, DeviceId device) => Level switch
    {
        ScopeLevel.Network => true,
        ScopeLevel.Region => RegionId is not null && RegionId == regionId,
        ScopeLevel.Store => Store == store,
        ScopeLevel.Device => Device == device,
        _ => false,
    };

    public override string ToString() => Level switch
    {
        ScopeLevel.Network => "network",
        ScopeLevel.Region => $"region:{RegionId}",
        ScopeLevel.Store => $"store:{Store}",
        ScopeLevel.Device => $"device:{Device}",
        _ => "unknown",
    };
}
