using RetailFlow.Cashier;
using RetailFlow.Payments;
using RetailFlow.Sales;
using RetailFlow.Sales.Events;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.UnitTests.Modules;

public class SaleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 14, 10, 0, 0, TimeSpan.FromHours(-3));
    private static readonly TefReference Card = new("123456", "SITEF-0001", "A1B2C3");

    private static Money Brl(decimal v) => new(v, Currency.BRL);

    private static UnitPrice Price(decimal v) => UnitPrice.Of(v, Currency.BRL);

    private static ProductCode Sku(string code = "7891000100103") => new(code);

    private static CashSession OpenSession() => CashSession.Open(
        CashSessionId.New(), TenantId.From(Guid.CreateVersion7()), StoreId.From(Guid.CreateVersion7()),
        RegisterId.From("003"), Guid.CreateVersion7(), BusinessDate.From(new DateOnly(2026, 11, 14)), Brl(100), T0);

    private static Sale NewSale(CashSession? session = null, long sequence = 1) =>
        Sale.Start(SaleId.New(), session ?? OpenSession(), sequence, T0).Value;

    // --- value objects --------------------------------------------------------

    [Theory]
    [InlineData(0.385)]
    [InlineData(1)]
    [InlineData(12.3456)]
    public void Quantity_AcceptsWeighedAmountsUpToFourDecimals(decimal value) =>
        Assert.Equal(value, Quantity.Of(value).Value);

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1.23456)]
    public void Quantity_RejectsWhatNfceWouldReject(decimal value) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.Of(value));

    [Fact]
    public void UnitPrice_KeepsItsPrecision_AndTheLineIsRoundedOnce()
    {
        // 0.385 kg at R$ 49.999/kg = 19.249615 -> 19.25. Rounding the price first
        // (R$ 50.00/kg) would give 19.25 here but drifts across a basket.
        var price = Price(49.999m);

        Assert.Equal(49.999m, price.Value);
        Assert.Equal(Brl(19.25m), price.Total(Quantity.Of(0.385m)));
    }

    [Fact]
    public void LineTotals_RoundHalfToEven()
    {
        Assert.Equal(Brl(0.12m), Price(0.125m).Total(Quantity.Of(1)));
        Assert.Equal(Brl(0.14m), Price(0.135m).Total(Quantity.Of(1)));
    }

    // --- discount allocation --------------------------------------------------

    [Fact]
    public void Allocation_SumsExactlyToTheDiscount()
    {
        // 10.00 over three equal lines: a naive split gives 3.33 x 3 = 9.99.
        var shares = DiscountAllocation.Allocate(10m, [5m, 5m, 5m]);

        Assert.Equal(10m, shares.Sum());
        Assert.Equal([3.34m, 3.33m, 3.33m], shares);
    }

    [Fact]
    public void Allocation_IsProportional_AndNeverExceedsALine()
    {
        var shares = DiscountAllocation.Allocate(1m, [0.01m, 99.99m]);

        Assert.Equal(1m, shares.Sum());
        Assert.True(shares[0] <= 0.01m);
    }

    [Fact]
    public void Allocation_OfTheWholeValue_ZeroesEveryLine() =>
        Assert.Equal([0.30m, 0.70m], DiscountAllocation.Allocate(1m, [0.30m, 0.70m]));

    [Fact]
    public void Allocation_LargerThanTheLines_IsRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => DiscountAllocation.Allocate(2m, [1m]));

    // --- the aggregate --------------------------------------------------------

    [Fact]
    public void ASale_TakesItsIdentityFromTheSession()
    {
        var session = OpenSession();
        var sale = NewSale(session, sequence: 42);

        Assert.Equal(TransactionKey.From(session.Tenant, session.Store, session.BusinessDate, session.Register, 42), sale.Key);
        Assert.Equal(session.Id, sale.Session);
        Assert.Equal(session.OperatorId, sale.OperatorId);
        Assert.IsType<SaleStarted>(Assert.Single(sale.DomainEvents));
    }

    [Fact]
    public void NoOpenSession_NoSale()
    {
        var session = OpenSession();
        session.BeginClosing();

        var result = Sale.Start(SaleId.New(), session, 1, T0);

        Assert.Equal("cashier.session_not_open", result.Error.Code);
    }

    [Fact]
    public void Totals_AddUpLineByLine()
    {
        var sale = NewSale();
        sale.AddLine(Sku("A"), Quantity.Of(2), Price(10m));
        sale.AddLine(Sku("B"), Quantity.Of(0.5m), Price(7.99m), lineDiscount: Brl(0.50m));

        Assert.Equal(Brl(24.00m), sale.Gross); // 20.00 + 4.00 (3.995 -> 4.00)
        Assert.Equal(Brl(0.50m), sale.LineDiscounts);
        Assert.Equal(Brl(23.50m), sale.Total);
    }

    [Fact]
    public void ACancelledLine_StaysForAudit_ButLeavesTheTotals()
    {
        var sale = NewSale();
        sale.AddLine(Sku("A"), Quantity.Of(1), Price(10m));
        sale.AddLine(Sku("B"), Quantity.Of(1), Price(5m));

        Assert.True(sale.CancelLine(2, "cliente desistiu").IsSuccess);

        Assert.Equal(2, sale.Lines.Count);
        Assert.True(sale.Lines[1].Cancelled);
        Assert.Equal("cliente desistiu", sale.Lines[1].CancellationReason);
        Assert.Equal(Brl(10m), sale.Total);
        Assert.Equal("sales.line_already_cancelled", sale.CancelLine(2, "de novo").Error.Code);
    }

    [Fact]
    public void ALineDiscount_CannotExceedTheLine()
    {
        var sale = NewSale();

        Assert.Equal("sales.discount_exceeds_line", sale.AddLine(Sku(), Quantity.Of(1), Price(5m), Brl(5.01m)).Error.Code);
    }

    [Fact]
    public void TheSaleDiscount_CannotExceedTheLines()
    {
        var sale = NewSale();
        sale.AddLine(Sku(), Quantity.Of(1), Price(10m), Brl(2m));

        Assert.Equal("sales.discount_exceeds_sale", sale.ApplyDiscount(Brl(8.01m)).Error.Code);
        Assert.True(sale.ApplyDiscount(Brl(8m)).IsSuccess);
    }

    [Fact]
    public void CancellingALine_CapsASaleDiscountThatNoLongerFits()
    {
        var sale = NewSale();
        sale.AddLine(Sku("A"), Quantity.Of(1), Price(10m));
        sale.AddLine(Sku("B"), Quantity.Of(1), Price(10m));
        sale.ApplyDiscount(Brl(15m));

        sale.CancelLine(2, "erro de bipagem");

        Assert.Equal(Brl(10m), sale.SaleDiscount);
        Assert.Equal(Brl(0m), sale.Total);
    }

    [Fact]
    public void Complete_SplitsTheSaleDiscountAcrossLines_ToTheCent()
    {
        var sale = NewSale();
        sale.AddLine(Sku("A"), Quantity.Of(1), Price(5m));
        sale.AddLine(Sku("B"), Quantity.Of(1), Price(5m));
        sale.AddLine(Sku("C"), Quantity.Of(1), Price(5m));
        sale.ApplyDiscount(Brl(10m));
        sale.AddPayment(PaymentMethod.Cash, Brl(5m));

        Assert.True(sale.Complete(T0.AddMinutes(3)).IsSuccess);

        var completed = sale.DomainEvents.OfType<SaleCompleted>().Single();
        Assert.Equal(5m, completed.Net);
        Assert.Equal(completed.Net, completed.Lines.Sum(l => l.Net));
        Assert.Equal(10m, completed.Lines.Sum(l => l.Discount));
    }

    [Fact]
    public void Change_IsOnlyGivenInCash()
    {
        var sale = NewSale();
        sale.AddLine(Sku(), Quantity.Of(1), Price(37.40m));

        Assert.Equal("sales.change_only_from_cash", sale.AddPayment(PaymentMethod.Pix, Brl(40m)).Error.Code);

        sale.AddPayment(PaymentMethod.Debit, Brl(20m), Card);
        sale.AddPayment(PaymentMethod.Cash, Brl(20m));
        sale.Complete(T0);

        Assert.Equal(Brl(2.60m), sale.Change);
    }

    [Fact]
    public void ACardPayment_NeedsItsTefReference()
    {
        var sale = NewSale();
        sale.AddLine(Sku(), Quantity.Of(1), Price(10m));

        Assert.Equal("sales.tef_required", sale.AddPayment(PaymentMethod.Credit, Brl(10m)).Error.Code);
        Assert.True(sale.AddPayment(PaymentMethod.Credit, Brl(10m), Card).IsSuccess);
        Assert.Equal(Card, sale.Payments.Single().Tef);
    }

    [Fact]
    public void Complete_RequiresALine_AndFullPayment()
    {
        var empty = NewSale();
        Assert.Equal("sales.no_lines", empty.Complete(T0).Error.Code);

        var sale = NewSale();
        sale.AddLine(Sku(), Quantity.Of(1), Price(10m));
        sale.AddPayment(PaymentMethod.Cash, Brl(9.99m));
        Assert.Equal("sales.underpaid", sale.Complete(T0).Error.Code);
    }

    [Fact]
    public void ALateLineCancel_CannotLeaveACardPaymentAboveTheTotal()
    {
        var sale = NewSale();
        sale.AddLine(Sku("A"), Quantity.Of(1), Price(10m));
        sale.AddLine(Sku("B"), Quantity.Of(1), Price(10m));
        sale.AddPayment(PaymentMethod.Credit, Brl(20m), Card);
        sale.CancelLine(2, "cliente desistiu");

        Assert.Equal("sales.change_only_from_cash", sale.Complete(T0).Error.Code);
    }

    [Fact]
    public void ACompletedSale_IsFrozen_AndIsNotCancelledHere()
    {
        var sale = NewSale();
        sale.AddLine(Sku(), Quantity.Of(1), Price(10m));
        sale.AddPayment(PaymentMethod.Cash, Brl(10m));
        sale.Complete(T0);

        Assert.Equal("sales.not_open", sale.AddLine(Sku(), Quantity.Of(1), Price(1m)).Error.Code);
        Assert.Equal("sales.already_completed", sale.Cancel("arrependimento", T0).Error.Code);
    }

    [Fact]
    public void AnOpenSale_CanBeCancelled_WithAReason()
    {
        var sale = NewSale();
        sale.AddLine(Sku(), Quantity.Of(1), Price(10m));

        Assert.Equal("sales.reason_required", sale.Cancel(" ", T0).Error.Code);
        Assert.True(sale.Cancel("cliente sem saldo", T0).IsSuccess);
        Assert.Equal(SaleStatus.Cancelled, sale.Status);
        Assert.Contains(sale.DomainEvents, e => e is SaleCancelled);
    }

    [Fact]
    public void Amounts_InAnotherCurrency_AreRejected()
    {
        var sale = NewSale();

        Assert.Equal("sales.currency_mismatch", sale.AddLine(Sku(), Quantity.Of(1), UnitPrice.Of(1m, Currency.USD)).Error.Code);
    }

    [Fact]
    public void TheNewHalfOfAnExchange_KeepsItsExchangeId_ThroughASnapshot()
    {
        var exchange = Guid.CreateVersion7();
        var sale = Sale.Start(SaleId.New(), OpenSession(), 2, T0, exchange).Value;
        sale.AddLine(Sku(), Quantity.Of(1m), Price(15m));
        sale.AddPayment(PaymentMethod.StoreCredit, Brl(9.90m));
        sale.AddPayment(PaymentMethod.Cash, Brl(5.10m));

        Assert.True(sale.Complete(T0).IsSuccess);
        Assert.Equal(exchange, Sale.Restore(sale.ToSnapshot()).ExchangeId);
        Assert.Null(NewSale().ExchangeId);
    }
}
