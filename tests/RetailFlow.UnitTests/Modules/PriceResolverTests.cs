using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreCatalog.Pricing;

namespace RetailFlow.UnitTests.Modules;

public class PriceResolverTests
{
    private static readonly StoreId Store = StoreId.From(Guid.CreateVersion7());
    private static readonly StoreId OtherStore = StoreId.From(Guid.CreateVersion7());
    private static readonly DateTimeOffset Midnight = new(2026, 11, 15, 0, 0, 0, TimeSpan.FromHours(-3));
    private static readonly DateTimeOffset LongAgo = Midnight.AddYears(-1);

    private static readonly ProductCode Coffee = new("7891000100103");
    private static readonly ProductCode Milk = new("7891000200200");
    private static readonly ProductCode Bread = new("2000000004521");

    private static CartLine Line(int n, ProductCode p, decimal q) => new(n, p, Quantity.Of(q));

    private static PricingResult Resolve(IReadOnlyList<CartLine> cart, IReadOnlyList<PriceRule> rules, DateTimeOffset at) =>
        PriceResolver.Resolve(cart, rules, Store, at, Currency.BRL);

    [Fact]
    public void APromotionStartingAtMidnight_AppliesAtMidnight_WithoutASync()
    {
        PriceRule[] rules =
        [
            new ListPrice("list-coffee", Coffee, 12.90m, null, LongAgo),
            new PromotionalPrice("promo-coffee", Coffee, 9.90m, null, Midnight, Midnight.AddDays(7)),
        ];

        var before = Resolve([Line(1, Coffee, 1)], rules, Midnight.AddSeconds(-1)).Lines.Single();
        var after = Resolve([Line(1, Coffee, 1)], rules, Midnight).Lines.Single();

        Assert.Equal(12.90m, before.UnitPrice.Value);
        Assert.Equal(9.90m, after.UnitPrice.Value);
        Assert.Equal("promo-coffee", after.Context.UnitPriceRuleId);
    }

    [Fact]
    public void WhenPricesDiverge_TheConsumerPaysTheLowest()
    {
        // A store-specific list price above the chain's promotion does not win: Lei 10.962, art. 5.
        PriceRule[] rules =
        [
            new ListPrice("list-store", Coffee, 13.50m, Store, LongAgo),
            new PromotionalPrice("promo-chain", Coffee, 11.00m, null, LongAgo),
        ];

        var line = Resolve([Line(1, Coffee, 1)], rules, Midnight).Lines.Single();

        Assert.Equal(11.00m, line.UnitPrice.Value);
        Assert.Contains("10962", Assert.Single(line.Context.LegalBasis), StringComparison.Ordinal);
    }

    [Fact]
    public void ARuleForAnotherStore_DoesNotApply()
    {
        PriceRule[] rules =
        [
            new ListPrice("list", Coffee, 12.90m, null, LongAgo),
            new PromotionalPrice("promo-other", Coffee, 5.00m, OtherStore, LongAgo),
        ];

        Assert.Equal(12.90m, Resolve([Line(1, Coffee, 1)], rules, Midnight).Lines.Single().UnitPrice.Value);
    }

    [Fact]
    public void AQuantityPrice_StartsAtItsMinimum()
    {
        PriceRule[] rules =
        [
            new ListPrice("list", Milk, 5.49m, null, LongAgo),
            new QuantityPrice("atacado-6", Milk, 6, 4.99m, null, LongAgo),
        ];

        Assert.Equal(5.49m, Resolve([Line(1, Milk, 5)], rules, Midnight).Lines.Single().UnitPrice.Value);
        Assert.Equal(4.99m, Resolve([Line(1, Milk, 6)], rules, Midnight).Lines.Single().UnitPrice.Value);
    }

    [Fact]
    public void Leve3Pague2_GivesOneUnitInEveryThree()
    {
        PriceRule[] rules =
        [
            new ListPrice("list", Milk, 5.49m, null, LongAgo),
            new BuyXPayY("leve3pague2", Milk, 3, 2, 10, null, LongAgo),
        ];

        var line = Resolve([Line(1, Milk, 7)], rules, Midnight).Lines.Single();

        Assert.Equal(38.43m, line.Gross.Amount);    // 7 x 5.49
        Assert.Equal(10.98m, line.Discount.Amount); // 2 free units
        Assert.Equal(27.45m, line.Net.Amount);
        Assert.Equal("leve3pague2", Assert.Single(line.Context.Promotions).RuleId);
    }

    [Fact]
    public void AWeighedItem_TakesUnitPrices_ButNoBasketPromotion()
    {
        PriceRule[] rules =
        [
            new ListPrice("list", Bread, 18.90m, null, LongAgo),
            new BuyXPayY("leve3pague2", Bread, 3, 2, 10, null, LongAgo),
        ];

        var line = Resolve([Line(1, Bread, 3.5m)], rules, Midnight).Lines.Single();

        Assert.Equal(0m, line.Discount.Amount);
        Assert.Empty(line.Context.Promotions);
    }

    [Fact]
    public void AKit_IsSplitAcrossItsLines_ToTheCent()
    {
        // Coffee 12.90 + 2 x Milk 5.49 = 23.88 regular; kit for 20.00 -> 3.88 off, split by value.
        PriceRule[] rules =
        [
            new ListPrice("list-coffee", Coffee, 12.90m, null, LongAgo),
            new ListPrice("list-milk", Milk, 5.49m, null, LongAgo),
            new ComboPrice("kit-cafe", new Dictionary<ProductCode, int> { [Coffee] = 1, [Milk] = 2 }, 20.00m, 1, null, LongAgo),
        ];

        var result = Resolve([Line(1, Coffee, 1), Line(2, Milk, 2)], rules, Midnight);

        Assert.Equal(3.88m, result.Lines.Sum(l => l.Discount.Amount));
        Assert.Equal(20.00m, result.Lines.Sum(l => l.Net.Amount));
        Assert.All(result.Lines, l => Assert.Equal("kit-cafe", Assert.Single(l.Context.Promotions).RuleId));
    }

    [Fact]
    public void EachUnit_TakesPartInOnePromotionOnly_InPriorityOrder()
    {
        // The kit (priority 1) consumes 2 milks; only 3 are left for "leve 3 pague 2".
        PriceRule[] rules =
        [
            new ListPrice("list-coffee", Coffee, 12.90m, null, LongAgo),
            new ListPrice("list-milk", Milk, 5.49m, null, LongAgo),
            new ComboPrice("kit-cafe", new Dictionary<ProductCode, int> { [Coffee] = 1, [Milk] = 2 }, 20.00m, 1, null, LongAgo),
            new BuyXPayY("leve3pague2", Milk, 3, 2, 2, null, LongAgo),
        ];

        var milk = Resolve([Line(1, Coffee, 1), Line(2, Milk, 5)], rules, Midnight).Lines.Single(l => l.Number == 2);

        Assert.Equal(["kit-cafe", "leve3pague2"], milk.Context.Promotions.Select(p => p.RuleId));
    }

    [Fact]
    public void AKitDearerThanItsUnits_IsNeverApplied()
    {
        PriceRule[] rules =
        [
            new ListPrice("list-coffee", Coffee, 1.00m, null, LongAgo),
            new ComboPrice("bad-kit", new Dictionary<ProductCode, int> { [Coffee] = 1 }, 2.00m, 1, null, LongAgo),
        ];

        Assert.Equal(0m, Resolve([Line(1, Coffee, 1)], rules, Midnight).Lines.Single().Discount.Amount);
    }

    [Fact]
    public void AProductWithoutAValidPrice_IsReported_NotSoldForZero()
    {
        var result = Resolve([Line(1, Coffee, 1)], [new ListPrice("expired", Coffee, 9m, null, LongAgo, LongAgo.AddDays(1))], Midnight);

        Assert.False(result.IsComplete);
        Assert.Equal([Coffee], result.Unpriced);
    }

    [Fact]
    public void TheSameInput_GivesTheSameResult()
    {
        PriceRule[] rules =
        [
            new ListPrice("b", Coffee, 9.90m, null, LongAgo),
            new ListPrice("a", Coffee, 9.90m, null, LongAgo),
        ];

        var first = Resolve([Line(1, Coffee, 1)], rules, Midnight).Lines.Single().Context.UnitPriceRuleId;
        var again = Resolve([Line(1, Coffee, 1)], [.. rules.Reverse()], Midnight).Lines.Single().Context.UnitPriceRuleId;

        Assert.Equal("a", first); // ties broken by id, not by the order the replica returned them
        Assert.Equal(first, again);
    }
}
