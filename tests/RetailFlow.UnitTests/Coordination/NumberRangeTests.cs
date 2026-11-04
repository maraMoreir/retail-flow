using RetailFlow.Coordination.Partitioning;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.UnitTests.Coordination;

/// <summary>
/// Partitioning, the first pillar: ranges leased per device cannot collide, so no
/// coordination is needed between devices.
/// </summary>
public class NumberRangeTests
{
    private static DeviceId Device() => DeviceId.From(Guid.CreateVersion7());

    [Fact]
    public void Take_WalksTheRangeThenRefuses()
    {
        var range = NumberRange.Lease(Device(), model: 65, series: 1, start: 10, end: 12);

        Assert.Equal(10, range.Take());
        Assert.Equal(11, range.Take());
        Assert.Equal(12, range.Take());

        Assert.True(range.IsExhausted);
        Assert.Throws<InvalidOperationException>(() => range.Take());
    }

    [Fact]
    public void RangesForDifferentDevices_NeverOverlap_EvenWithIdenticalNumbers()
    {
        // The whole point of partitioning: identical number windows on two devices are
        // not a conflict, because the device is part of the identity.
        var a = NumberRange.Lease(Device(), 65, 1, 1, 1000);
        var b = NumberRange.Lease(Device(), 65, 1, 1, 1000);

        Assert.False(a.Overlaps(b));
    }

    [Fact]
    public void OverlappingRangesOnTheSameDevice_AreDetected()
    {
        var device = Device();
        var a = NumberRange.Lease(device, 65, 1, 1, 1000);
        var b = NumberRange.Lease(device, 65, 1, 500, 1500);

        Assert.True(a.Overlaps(b));
    }

    [Fact]
    public void AdjacentRangesOnTheSameDevice_DoNotOverlap()
    {
        var device = Device();
        var a = NumberRange.Lease(device, 65, 1, 1, 1000);
        var b = NumberRange.Lease(device, 65, 1, 1001, 2000);

        Assert.False(a.Overlaps(b));
    }

    [Fact]
    public void SameNumbersButDifferentSeries_DoNotOverlap()
    {
        var device = Device();
        var a = NumberRange.Lease(device, 65, 1, 1, 100);
        var b = NumberRange.Lease(device, 65, 2, 1, 100);

        Assert.False(a.Overlaps(b));
    }

    [Fact]
    public void UnusedTail_ReportsWhatMustBeVoided()
    {
        // Numbers granted and never used have to be formally invalidated - unexplained
        // gaps in fiscal numbering are a finding during an audit.
        var range = NumberRange.Lease(Device(), 65, 1, 1, 10);
        range.Take();
        range.Take();

        Assert.Equal((3L, 10L), range.UnusedTail());
    }

    [Fact]
    public void UnusedTail_IsEmptyOnceSpent()
    {
        var range = NumberRange.Lease(Device(), 65, 1, 1, 1);
        range.Take();

        Assert.Null(range.UnusedTail());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(55)]
    [InlineData(65)]
    public void OnlyFiscalModelsAreAccepted(int model)
    {
        var act = () => NumberRange.Lease(Device(), model, 1, 1, 10);

        if (model is 55 or 65)
        {
            Assert.NotNull(act());
        }
        else
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => act());
        }
    }
}
