using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Legal;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.StoreCatalog.Pricing;

/// <summary>A line of the cart before pricing.</summary>
public sealed record CartLine(int Number, ProductCode Product, Quantity Quantity);

/// <summary>A promotion that took money off a line, and how much.</summary>
public sealed record AppliedPromotion(string RuleId, decimal Discount);

/// <summary>
/// Why a line costs what it costs (ADR-0009): the unit-price rule that won and every
/// promotion that took part. Stored on the sale line as pricing_context, so "why did this
/// receipt say R$ 19,90?" is answered by re-running the resolver with the same input.
/// </summary>
public sealed record PricingContext(string UnitPriceRuleId, IReadOnlyList<AppliedPromotion> Promotions, IReadOnlyList<string> LegalBasis);

public sealed record PricedLine(int Number, ProductCode Product, Quantity Quantity, UnitPrice UnitPrice, Money Discount, PricingContext Context)
{
    public Money Gross => UnitPrice.Total(Quantity);

    public Money Net => Gross - Discount;
}

public sealed record PricingResult(IReadOnlyList<PricedLine> Lines, IReadOnlyList<ProductCode> Unpriced)
{
    public bool IsComplete => Unpriced.Count == 0;
}

/// <summary>
/// Resolves a cart against the replicated rules. A pure function: same cart, same rules,
/// same instant - same result, offline or online, at the till or in an audit a year later.
///
/// <list type="number">
/// <item>Unit price: among the list, promotional and quantity prices valid now for this
/// store, the <b>lowest</b> wins. Not a design preference - Lei 10.962/2004 says that when
/// the store shows divergent prices for the same product, the consumer pays the lower.</item>
/// <item>Basket promotions, by priority then id, each unit taking part in at most one;
/// discounts in cents, a combo's discount split across its lines to the cent.</item>
/// </list>
/// Weighed (fractional) quantities take unit prices but no basket promotion - "leve 3" of
/// 0.385 kg is not a thing.
/// </summary>
public static class PriceResolver
{
    public static readonly LegalReference LowestPriceRule =
        LegalReference.From("urn:lex:br:federal:lei:2004-10-11;10962", "art. 5");

    public static PricingResult Resolve(
        IReadOnlyList<CartLine> cart, IReadOnlyList<PriceRule> rules, StoreId store, DateTimeOffset at, Currency currency)
    {
        ArgumentNullException.ThrowIfNull(cart);
        ArgumentNullException.ThrowIfNull(rules);
        var valid = rules.Where(r => r.IsValidAt(at, store)).ToList();

        var unpriced = new List<ProductCode>();
        var priced = new List<(CartLine Line, UnitPrice Price, string RuleId)>();
        foreach (var line in cart.OrderBy(l => l.Number))
        {
            var candidates = valid
                .Select(r => r switch
                {
                    ListPrice p when p.Product == line.Product => (Rule: r, Price: (decimal?)p.Price),
                    PromotionalPrice p when p.Product == line.Product => (Rule: r, Price: p.Price),
                    QuantityPrice p when p.Product == line.Product && line.Quantity.Value >= p.MinimumQuantity => (Rule: r, Price: p.Price),
                    _ => (Rule: r, Price: null),
                })
                .Where(c => c.Price is not null)
                .OrderBy(c => c.Price)
                .ThenBy(c => c.Rule.Id, StringComparer.Ordinal)
                .FirstOrDefault();

            if (candidates.Price is null)
            {
                unpriced.Add(line.Product);
                continue;
            }

            priced.Add((line, UnitPrice.Of(candidates.Price.Value, currency), candidates.Rule.Id));
        }

        var promotions = priced.ToDictionary(p => p.Line.Number, _ => new List<AppliedPromotion>());
        var free = priced.ToDictionary(p => p.Line.Number, p => IsWhole(p.Line.Quantity) ? (int)p.Line.Quantity.Value : 0);

        foreach (var promotion in valid.OfType<BasketPromotion>().OrderBy(p => p.Priority).ThenBy(p => p.Id, StringComparer.Ordinal))
        {
            switch (promotion)
            {
                case BuyXPayY bxpy when bxpy.Buy > bxpy.Pay && bxpy.Pay >= 0:
                    foreach (var (line, price, _) in priced.Where(p => p.Line.Product == bxpy.Product))
                    {
                        var groups = free[line.Number] / bxpy.Buy;
                        if (groups == 0) continue;
                        free[line.Number] -= groups * bxpy.Buy;
                        var units = groups * (bxpy.Buy - bxpy.Pay);
                        promotions[line.Number].Add(new AppliedPromotion(bxpy.Id, Cents(units * price.Value)));
                    }

                    break;

                case ComboPrice combo when combo.Components.Count > 0:
                    ApplyCombo(combo, priced, free, promotions);
                    break;
            }
        }

        var lines = priced.Select(p =>
        {
            var applied = promotions[p.Line.Number];
            var gross = p.Price.Total(p.Line.Quantity).Amount;
            var discount = Math.Min(applied.Sum(a => a.Discount), gross);
            return new PricedLine(
                p.Line.Number, p.Line.Product, p.Line.Quantity, p.Price, new Money(discount, currency),
                new PricingContext(p.RuleId, applied, [LowestPriceRule.ToString()]));
        }).ToList();

        return new PricingResult(lines, unpriced);
    }

    private static void ApplyCombo(
        ComboPrice combo,
        List<(CartLine Line, UnitPrice Price, string RuleId)> priced,
        Dictionary<int, int> free,
        Dictionary<int, List<AppliedPromotion>> promotions)
    {
        // One line per component (the first), so units are counted in one place.
        var members = combo.Components
            .Select(c => (Component: c, Entry: priced.FirstOrDefault(p => p.Line.Product == c.Key)))
            .ToList();
        if (members.Any(m => m.Entry.Line is null || m.Component.Value <= 0)) return;

        var kits = members.Min(m => free[m.Entry.Line.Number] / m.Component.Value);
        if (kits == 0) return;

        var regular = members.Select(m => Cents(m.Component.Value * m.Entry.Price.Value)).ToArray();
        var discountPerKit = regular.Sum() - combo.Price;
        if (discountPerKit <= 0m) return; // the kit is no bargain: never charge more than the units

        var shares = SplitToTheCent(discountPerKit * kits, [.. regular.Select(r => r * kits)]);
        for (var i = 0; i < members.Count; i++)
        {
            var number = members[i].Entry.Line.Number;
            free[number] -= kits * members[i].Component.Value;
            promotions[number].Add(new AppliedPromotion(combo.Id, shares[i]));
        }
    }

    /// <summary>Largest remainder: the shares add up to the total exactly.</summary>
    private static decimal[] SplitToTheCent(decimal total, decimal[] weights)
    {
        var sum = weights.Sum();
        var shares = weights.Select(w => Math.Floor(total * w / sum * 100m) / 100m).ToArray();
        var left = (int)Math.Round((total - shares.Sum()) * 100m);
        foreach (var i in Enumerable.Range(0, weights.Length).OrderByDescending(i => total * weights[i] / sum - shares[i]).ThenBy(i => i).Take(left))
        {
            shares[i] += 0.01m;
        }

        return shares;
    }

    private static bool IsWhole(Quantity q) => q.Value == decimal.Truncate(q.Value);

    private static decimal Cents(decimal value) => decimal.Round(value, 2, MidpointRounding.ToEven);
}
