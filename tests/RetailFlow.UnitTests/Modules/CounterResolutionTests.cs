using RetailFlow.Cashier;
using RetailFlow.Fiscal.Taxation;
using RetailFlow.Sales;
using RetailFlow.Sales.Events;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreCatalog.Pricing;

namespace RetailFlow.UnitTests.Modules;

/// <summary>
/// Fase 2's "done when": a real cart produces, offline and reproducibly, the values the
/// NFC-e requires. Nothing here touches a network - it is what the Store Edge runs.
/// </summary>
public class CounterResolutionTests
{
    private static readonly DateTimeOffset At = new(2026, 11, 15, 10, 0, 0, TimeSpan.FromHours(-3));
    private static readonly ProductCode Coffee = new("7891000100103");
    private static readonly ProductCode Milk = new("7891000200200");
    private static readonly ProductCode Beer = new("7896045504831");

    private static readonly PriceRule[] Rules =
    [
        new ListPrice("list-coffee", Coffee, 12.90m, null, At.AddYears(-1)),
        new PromotionalPrice("promo-coffee", Coffee, 9.90m, null, At.AddDays(-1), At.AddDays(6)),
        new ListPrice("list-milk", Milk, 5.49m, null, At.AddYears(-1)),
        new BuyXPayY("leve3pague2-milk", Milk, 3, 2, 1, null, At.AddDays(-1)),
        new ListPrice("list-beer", Beer, 4.79m, null, At.AddYears(-1)),
    ];

    private static readonly Dictionary<ProductCode, TaxClassification> TaxMatrix = new()
    {
        [Coffee] = new("09012100", null, 0, "5102", IcmsTreatment.Taxed, 18m),
        [Milk] = new("04012010", null, 0, "5102", IcmsTreatment.TaxedWithBaseReduction, 18m, IcmsBaseReduction: 61.11m, PisCofins: PisCofinsTreatment.ZeroRate),
        [Beer] = new("22030000", "0302100", 0, "5405", IcmsTreatment.StAlreadyWithheld, 0m, PisCofins: PisCofinsTreatment.Monophasic),
    };

    private static (SaleCompleted Sale, DocumentTaxes Taxes) RingUp()
    {
        var session = CashSession.Open(CashSessionId.New(), TenantId.From(Guid.CreateVersion7()), StoreId.From(Guid.CreateVersion7()),
            RegisterId.From("003"), Guid.CreateVersion7(), BusinessDate.From(new DateOnly(2026, 11, 15)), new Money(100, Currency.BRL), At);

        var priced = PriceResolver.Resolve(
            [new CartLine(1, Coffee, Quantity.Of(2)), new CartLine(2, Milk, Quantity.Of(3)), new CartLine(3, Beer, Quantity.Of(6))],
            Rules, session.Store, At, Currency.BRL);
        Assert.True(priced.IsComplete);

        var sale = Sale.Start(SaleId.New(), session, 1, At).Value;
        foreach (var line in priced.Lines) Assert.True(sale.AddPricedLine(line).IsSuccess);
        sale.AddPayment(PaymentMethod.Cash, new Money(100, Currency.BRL));
        Assert.True(sale.Complete(At).IsSuccess);

        var completed = sale.DomainEvents.OfType<SaleCompleted>().Single();
        var taxes = TaxEngine.Compute(
            [.. completed.Lines.Select(l => new TaxableItem(l.LineNumber, l.ProductCode, l.Net, TaxMatrix[new ProductCode(l.ProductCode)]))],
            new StoreTaxProfile("SP", TaxRegime.Normal, PisCofinsRegime.NonCumulative),
            IbsCbsRates.TestYear2026);
        return (completed, taxes);
    }

    [Fact]
    public void ARealCart_ProducesTheValuesTheNfceNeeds()
    {
        var (sale, taxes) = RingUp();

        // Coffee 2 x 9.90 (promo) = 19.80; milk 3 x 5.49 - 1 free = 10.98; beer 6 x 4.79 = 28.74.
        Assert.Equal([19.80m, 10.98m, 28.74m], sale.Lines.Select(l => l.Net));
        Assert.Equal(59.52m, sale.Net);
        Assert.Equal(40.48m, sale.Change);

        Assert.Equal(["00", "20", "60"], taxes.Items.Select(i => i.Of(TaxEngine.IcmsTax).Code));
        Assert.Equal(3.56m, taxes.Items[0].Of(TaxEngine.IcmsTax).Value);   // 18% x 19.80
        Assert.Equal(0.77m, taxes.Items[1].Of(TaxEngine.IcmsTax).Value);   // 18% x 4.27 (10.98 reduced 61.11%)
        Assert.Equal(0m, taxes.Items[2].Of(TaxEngine.IcmsTax).Value);      // ST withheld upstream
        Assert.Equal(4.33m, taxes.Total(TaxEngine.IcmsTax));
        Assert.Equal(["5102", "5102", "5405"], taxes.Items.Select(i => i.Cfop));
        Assert.All(taxes.Items, i => Assert.Contains(i.Taxes, t => t.Tax == TaxEngine.CbsTax));
    }

    [Fact]
    public void TheSameCart_GivesTheSameDocument_EveryTime()
    {
        var (firstSale, firstTaxes) = RingUp();
        var (againSale, againTaxes) = RingUp();

        Assert.Equal(firstSale.Lines.Select(l => (l.Net, l.Discount)), againSale.Lines.Select(l => (l.Net, l.Discount)));
        Assert.Equal(
            firstTaxes.Items.SelectMany(i => i.Taxes).Select(t => (t.Tax, t.Code, t.Base, t.Value)),
            againTaxes.Items.SelectMany(i => i.Taxes).Select(t => (t.Tax, t.Code, t.Base, t.Value)));
    }
}
