using RetailFlow.Cashier;
using RetailFlow.Payments;
using RetailFlow.Returns;
using RetailFlow.Returns.Events;
using RetailFlow.Sales;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.UnitTests.Modules;

/// <summary>ADR-0017: a return is its own aggregate, partial by item, never a negative sale.</summary>
public class ReturnTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 14, 10, 0, 0, TimeSpan.FromHours(-3));
    private static readonly TefReference Card = new("123456", "SITEF-0001", "A1B2C3");
    private static readonly Guid Operator = Guid.CreateVersion7();
    private static readonly Guid Manager = Guid.CreateVersion7();
    private static readonly ReturnSettings Settings = new(RegretWindowDays: 30, ApprovalLimit: 200m);

    private static Money Brl(decimal v) => new(v, Currency.BRL);

    /// <summary>
    /// Line 1: 3 × 10.00; line 2: 1 × 50.00 with 5.00 off; sale discount 10.00 (allocated
    /// pro rata). Total 65.00, paid 40.00 by card and 30.00 cash (5.00 change).
    /// </summary>
    private static Sale CompletedSale(bool cardOnly = false)
    {
        var session = CashSession.Open(
            CashSessionId.New(), TenantId.From(Guid.CreateVersion7()), StoreId.From(Guid.CreateVersion7()),
            RegisterId.From("003"), Operator, BusinessDate.From(new DateOnly(2026, 11, 14)), Brl(100), T0);
        var sale = Sale.Start(SaleId.New(), session, 1, T0).Value;
        sale.AddLine(new ProductCode("7891000100103"), Quantity.Of(3), UnitPrice.Of(10m, Currency.BRL));
        sale.AddLine(new ProductCode("7891000200200"), Quantity.Of(1), UnitPrice.Of(50m, Currency.BRL), Brl(5m));
        sale.ApplyDiscount(Brl(10m));
        if (cardOnly)
        {
            sale.AddPayment(PaymentMethod.Credit, Brl(65m), Card);
        }
        else
        {
            sale.AddPayment(PaymentMethod.Credit, Brl(40m), Card);
            sale.AddPayment(PaymentMethod.Cash, Brl(30m));
        }

        Assert.True(sale.Complete(T0).IsSuccess);
        return sale;
    }

    private static Return Open(Sale sale, ReturnHistory? history = null, DateTimeOffset? at = null) =>
        Return.Start(ReturnId.New(), sale, history ?? ReturnHistory.None, Operator, at ?? T0.AddDays(2)).Value;

    [Fact]
    public void AnOpenSale_IsNotReturned_ItIsCancelled()
    {
        var session = CashSession.Open(
            CashSessionId.New(), TenantId.From(Guid.CreateVersion7()), StoreId.From(Guid.CreateVersion7()),
            RegisterId.From("003"), Operator, BusinessDate.From(new DateOnly(2026, 11, 14)), Brl(100), T0);
        var open = Sale.Start(SaleId.New(), session, 1, T0).Value;

        Assert.Equal("returns.sale_not_completed", Return.Start(ReturnId.New(), open, ReturnHistory.None, Operator, T0).Error.Code);
    }

    [Fact]
    public void APartialReturn_RefundsTheShareActuallyPaid_NotTheShelfPrice()
    {
        var sale = CompletedSale();
        var line1Net = sale.Lines[0].Net.Amount; // 30.00 minus its share of the sale discount
        var ret = Open(sale);

        var item = ret.AddItem(1, Quantity.Of(1), ReturnReason.Regret, Settings);

        Assert.True(item.IsSuccess);
        Assert.Equal(Math.Round(line1Net / 3, 2, MidpointRounding.AwayFromZero), item.Value.Refund.Amount);
        Assert.True(item.Value.Refund.Amount < 10m); // the discount the customer got is not refunded
    }

    [Fact]
    public void ReturningALine_PieceByPiece_AddsUpExactlyToTheLine()
    {
        var sale = CompletedSale();
        var ret = Open(sale);

        var parts = Enumerable.Range(0, 3).Sum(_ => ret.AddItem(1, Quantity.Of(1), ReturnReason.Regret, Settings).Value.Refund.Amount);

        Assert.Equal(sale.Lines[0].Net.Amount, parts);
    }

    [Fact]
    public void NoLine_CanBeReturnedTwice_AcrossReturns()
    {
        var sale = CompletedSale();
        var history = new ReturnHistory(new Dictionary<int, decimal> { [1] = 2m }, new Dictionary<int, decimal>());
        var ret = Open(sale, history);

        Assert.True(ret.AddItem(1, Quantity.Of(1), ReturnReason.Regret, Settings).IsSuccess);
        var again = ret.AddItem(1, Quantity.Of(1), ReturnReason.Regret, Settings);

        Assert.Equal("returns.more_than_sold", again.Error.Code);
        Assert.Equal("returns.line_not_sold", ret.AddItem(9, Quantity.Of(1), ReturnReason.Regret, Settings).Error.Code);
    }

    [Fact]
    public void RegretHasACommercialWindow_ADefectDoesNot()
    {
        var sale = CompletedSale();
        var late = Open(sale, at: T0.AddDays(45));

        Assert.Equal("returns.window_closed", late.AddItem(1, Quantity.Of(1), ReturnReason.Regret, Settings).Error.Code);
        var defect = late.AddItem(2, Quantity.Of(1), ReturnReason.Defect, Settings);
        Assert.True(defect.IsSuccess); // CDC: the store's window does not shorten a consumer right
        Assert.True(defect.Value.ToQuarantine);
    }

    [Fact]
    public void AboveTheLimit_AManagerOtherThanTheOperatorMustApprove()
    {
        var sale = CompletedSale();
        var ret = Open(sale);
        ret.AddItem(1, Quantity.Of(3), ReturnReason.Regret, Settings);
        ret.AddItem(2, Quantity.Of(1), ReturnReason.Defect, Settings);

        Assert.True(ret.Submit(new ReturnSettings(30, ApprovalLimit: 50m)).IsSuccess);
        Assert.Equal(ReturnStatus.AwaitingApproval, ret.Status);
        Assert.Equal("returns.not_approved", ret.Complete(T0).Error.Code); // never refunded on its own
        Assert.Equal("returns.self_approval", ret.Approve(Operator).Error.Code);

        Assert.True(ret.Approve(Manager).IsSuccess);
        Assert.True(ret.Complete(T0.AddDays(2)).IsSuccess);
        Assert.Equal(Manager, ret.ApprovedBy);
    }

    [Fact]
    public void WithinTheLimit_ItIsApprovedAtOnce_AndAnEmptyReturnIsRefused()
    {
        var ret = Open(CompletedSale());
        Assert.Equal("returns.no_items", ret.Submit(Settings).Error.Code);

        ret.AddItem(1, Quantity.Of(1), ReturnReason.Regret, Settings);
        ret.Submit(Settings);

        Assert.Equal(ReturnStatus.Approved, ret.Status);
        Assert.Equal("returns.not_open", ret.AddItem(1, Quantity.Of(1), ReturnReason.Regret, Settings).Error.Code);
    }

    [Fact]
    public void TheRefund_GoesBackToTheCardFirst_ThenCash_NetOfChange()
    {
        var sale = CompletedSale();
        var ret = Open(sale);
        ret.AddItem(1, Quantity.Of(3), ReturnReason.Regret, Settings);
        ret.AddItem(2, Quantity.Of(1), ReturnReason.Regret, Settings);
        ret.Submit(new ReturnSettings(30, 1000m));

        var plan = ret.RefundPlan();

        Assert.Equal(65m, ret.Total.Amount);
        Assert.Equal([(PaymentMethod.Credit, 40m), (PaymentMethod.Cash, 25m)], plan.Select(p => (p.Method, p.Amount.Amount)));
        Assert.Equal(Card, plan[0].Tef); // the acquirer refund is issued against the original transaction
    }

    [Fact]
    public void TheRefundPlan_SkipsWhatEarlierReturnsAlreadyRefunded()
    {
        var sale = CompletedSale();
        var history = new ReturnHistory(new Dictionary<int, decimal> { [2] = 1m }, new Dictionary<int, decimal> { [0] = 40m });
        var ret = Open(sale, history);
        ret.AddItem(1, Quantity.Of(1), ReturnReason.Regret, Settings);
        ret.Submit(Settings);

        var share = Assert.Single(ret.RefundPlan());

        Assert.Equal(PaymentMethod.Cash, share.Method);
        Assert.Equal(ret.Total, share.Amount);
    }

    [Fact]
    public void Completing_RaisesTheEventTheRestOfTheChainReactsTo()
    {
        var sale = CompletedSale(cardOnly: true);
        var exchange = Guid.CreateVersion7();
        var ret = Return.Start(ReturnId.New(), sale, ReturnHistory.None, Operator, T0.AddDays(1), exchange).Value;
        ret.AddItem(2, Quantity.Of(1), ReturnReason.Defect, Settings);
        ret.Submit(Settings);

        ret.Complete(T0.AddDays(1));

        var done = Assert.IsType<ReturnCompleted>(Assert.Single(ret.DomainEvents));
        Assert.Equal((sale.Id.Value, exchange), (done.SaleId, done.ExchangeId));
        var item = Assert.Single(done.Items);
        Assert.True(item.ToQuarantine);
        Assert.Equal(done.Total, Assert.Single(done.Refunds).Amount);
        Assert.Equal("SITEF-0001", done.Refunds[0].TefTransactionId);
    }
}
