using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.UnitTests.Identity;

/// <summary>
/// The business day is not the wall clock, and getting that wrong moves money between
/// accounting periods.
/// </summary>
public class BusinessDateTests
{
    private static readonly TimeOnly DayStart = new(06, 00);

    [Fact]
    public void SaleAfterMidnightBelongsToThePreviousBusinessDay()
    {
        // 00:30 on the 15th, with the day rolling over at 06:00, is still the 14th as far
        // as the cash session and the Z report are concerned.
        var date = BusinessDate.Resolve(new DateTime(2026, 3, 15, 0, 30, 0), DayStart);

        Assert.Equal("2026-03-14", date.ToString());
    }

    [Fact]
    public void SaleAfterTheRolloverBelongsToTheSameDay()
    {
        var date = BusinessDate.Resolve(new DateTime(2026, 3, 15, 9, 0, 0), DayStart);

        Assert.Equal("2026-03-15", date.ToString());
    }

    [Fact]
    public void ExactlyAtTheRollover_StartsTheNewDay()
    {
        var date = BusinessDate.Resolve(new DateTime(2026, 3, 15, 6, 0, 0), DayStart);

        Assert.Equal("2026-03-15", date.ToString());
    }

    [Fact]
    public void AMidnightRolloverBehavesLikeTheCalendar()
    {
        // A store that closes its day at midnight makes business date and calendar date
        // agree - which is why the rollover is a per-store parameter, not a constant.
        var date = BusinessDate.Resolve(new DateTime(2026, 3, 15, 0, 30, 0), new TimeOnly(0, 0));

        Assert.Equal("2026-03-15", date.ToString());
    }

    [Fact]
    public void IsOrderedAndIsoFormatted()
    {
        var a = BusinessDate.From(new DateOnly(2026, 3, 14));
        var b = BusinessDate.From(new DateOnly(2026, 3, 15));

        Assert.True(a < b);
        Assert.Equal(b, a.Next());
        Assert.Equal(a, b.Previous());
        Assert.Equal("2026-03-14", a.ToString());
    }
}
