using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreCatalog.Pricing;

namespace RetailFlow.Sales;

/// <summary>
/// One line of a sale. Lives only inside <see cref="Sale"/>.
///
/// A cancelled line is kept, flagged, with its reason - never deleted. Cancelling an item
/// after ringing it up is one of the classic ways money leaves a till, so the record of it
/// has to survive; it is simply excluded from the totals.
/// </summary>
public sealed class SaleLine
{
    public int Number { get; private set; }

    public ProductCode Product { get; private set; } = null!;

    public Quantity Quantity { get; private set; }

    public UnitPrice UnitPrice { get; private set; }

    /// <summary>Discount given on this item at the till.</summary>
    public Money LineDiscount { get; private set; } = null!;

    /// <summary>This line's share of a sale-level discount. Fixed when the sale completes.</summary>
    public Money AllocatedDiscount { get; private set; } = null!;

    /// <summary>
    /// Why the line costs what it costs (ADR-0009): the winning price rule and the
    /// promotions applied. Null for a line priced without the resolver (manual price).
    /// </summary>
    public PricingContext? Pricing { get; private set; }

    public bool Cancelled { get; private set; }

    public string? CancellationReason { get; private set; }

    /// <summary>Quantity times unit price, rounded once to cents.</summary>
    public Money Gross => UnitPrice.Total(Quantity);

    /// <summary>What the customer pays for this line.</summary>
    public Money Net => Gross - LineDiscount - AllocatedDiscount;

    internal SaleLine(int number, ProductCode product, Quantity quantity, UnitPrice unitPrice, Money lineDiscount, PricingContext? pricing = null)
    {
        Pricing = pricing;
        Number = number;
        Product = product;
        Quantity = quantity;
        UnitPrice = unitPrice;
        LineDiscount = lineDiscount;
        AllocatedDiscount = Money.Zero(unitPrice.Currency);
    }

    // EF Core
    private SaleLine()
    {
    }

    internal void Cancel(string reason)
    {
        Cancelled = true;
        CancellationReason = reason;
    }

    internal void Allocate(Money share) => AllocatedDiscount = share;
}
