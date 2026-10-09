using RetailFlow.Coordination.Partitioning;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.UnitTests.Coordination;

/// <summary>
/// Parameter resolution is a pure function over values the device already holds, which
/// is what lets it work with the link down.
/// </summary>
public class ParameterResolverTests
{
    private static readonly Guid Region = Guid.CreateVersion7();
    private static readonly StoreId Store = StoreId.From(Guid.CreateVersion7());
    private static readonly DeviceId Device = DeviceId.From(Guid.CreateVersion7());
    private static readonly DateTimeOffset Now = new(2026, 3, 14, 12, 0, 0, TimeSpan.Zero);

    private static ScopedValue<int> V(ParameterScope scope, int value, DateTimeOffset? from = null) =>
        new(scope, value, from ?? Now.AddDays(-30), null);

    [Fact]
    public void MostSpecificScopeWins()
    {
        var candidates = new[]
        {
            V(ParameterScope.Network(), 1),
            V(ParameterScope.Region(Region), 2),
            V(ParameterScope.ForStore(Store), 3),
            V(ParameterScope.ForDevice(Device), 4),
        };

        Assert.True(ParameterResolver.TryResolve(candidates, Region, Store, Device, Now, out var value));
        Assert.Equal(4, value);
    }

    [Fact]
    public void FallsBackUpTheChain()
    {
        var candidates = new[] { V(ParameterScope.Network(), 1), V(ParameterScope.Region(Region), 2) };

        Assert.True(ParameterResolver.TryResolve(candidates, Region, Store, Device, Now, out var value));
        Assert.Equal(2, value);
    }

    [Fact]
    public void IgnoresScopesThatDoNotCoverThisDevice()
    {
        var otherStore = ParameterScope.ForStore(StoreId.From(Guid.CreateVersion7()));
        var candidates = new[] { V(ParameterScope.Network(), 1), V(otherStore, 99) };

        Assert.True(ParameterResolver.TryResolve(candidates, Region, Store, Device, Now, out var value));
        Assert.Equal(1, value);
    }

    [Fact]
    public void RespectsEffectiveDating()
    {
        // A rule meant for tomorrow must not apply today, even though the device already
        // holds it - that is the point of shipping rules ahead of time.
        var candidates = new[]
        {
            V(ParameterScope.ForStore(Store), 10),
            new ScopedValue<int>(ParameterScope.ForStore(Store), 20, Now.AddDays(1), null),
        };

        Assert.True(ParameterResolver.TryResolve(candidates, Region, Store, Device, Now, out var today));
        Assert.Equal(10, today);

        Assert.True(ParameterResolver.TryResolve(candidates, Region, Store, Device, Now.AddDays(2), out var later));
        Assert.Equal(20, later);
    }

    [Fact]
    public void ExpiredValuesAreSkipped()
    {
        var expired = new ScopedValue<int>(ParameterScope.ForDevice(Device), 99, Now.AddDays(-10), Now.AddDays(-1));
        var candidates = new[] { V(ParameterScope.Network(), 1), expired };

        Assert.True(ParameterResolver.TryResolve(candidates, Region, Store, Device, Now, out var value));
        Assert.Equal(1, value);
    }

    [Fact]
    public void NoCandidate_ResolvesToNothing()
    {
        Assert.False(ParameterResolver.TryResolve(Array.Empty<ScopedValue<int>>(), Region, Store, Device, Now, out _));
    }
}
