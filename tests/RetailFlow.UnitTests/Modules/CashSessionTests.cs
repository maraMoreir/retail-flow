using RetailFlow.Cashier;
using RetailFlow.Cashier.Events;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.UnitTests.Modules;

public class CashSessionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 14, 8, 0, 0, TimeSpan.FromHours(-3));
    private static readonly Guid Manager = Guid.CreateVersion7();

    private static Money Brl(decimal v) => new(v, Currency.BRL);

    private static CashSession OpenWith(decimal opening = 100m) => CashSession.Open(
        CashSessionId.New(), TenantId.From(Guid.CreateVersion7()), StoreId.From(Guid.CreateVersion7()), RegisterId.From("003"), Guid.CreateVersion7(),
        BusinessDate.From(new DateOnly(2026, 11, 14)), Brl(opening), T0);

    private static Dictionary<PaymentMethod, decimal> Declared(params (PaymentMethod m, decimal v)[] values) =>
        values.ToDictionary(x => x.m, x => x.v);

    // ------------------------------------------------------------ abertura e venda

    [Fact]
    public void Open_AcceptsSalesAndRaisesEvent()
    {
        var s = OpenWith();

        Assert.Equal(CashSessionStatus.Open, s.Status);
        Assert.True(s.EnsureAcceptsSales().IsSuccess);
        Assert.IsType<CashSessionOpenedEvent>(Assert.Single(s.DomainEvents));
    }

    [Fact]
    public void NoOpenSession_NoSale()
    {
        // A invariante do ADR-0018: a regra mora no domínio, não na tela.
        var s = OpenWith();
        s.BeginClosing();

        var r = s.EnsureAcceptsSales();
        Assert.True(r.IsFailure);
        Assert.Equal("cashier.session_not_open", r.Error.Code);
        Assert.True(s.RecordPayment(PaymentMethod.Cash, Brl(10)).IsFailure);
    }

    [Fact]
    public void Payment_InAnotherCurrency_IsRejected() =>
        Assert.Equal("cashier.currency_mismatch",
            OpenWith().RecordPayment(PaymentMethod.Cash, new Money(10, Currency.USD)).Error.Code);

    // ------------------------------------------------------------ sangria e suprimento

    [Fact]
    public void Withdrawal_CannotExceedTheCashInTheDrawer()
    {
        var s = OpenWith(opening: 100m);
        s.RecordPayment(PaymentMethod.Cash, Brl(50));
        s.RecordPayment(PaymentMethod.Credit, Brl(500)); // cartão não está na gaveta

        Assert.Equal("cashier.insufficient_cash", s.Withdraw(Brl(151), "cofre", Manager, T0).Error.Code);
        Assert.True(s.Withdraw(Brl(150), "cofre", Manager, T0).IsSuccess);
    }

    [Theory]
    [InlineData("", "cashier.reason_required")]
    [InlineData("   ", "cashier.reason_required")]
    public void Withdrawal_NeedsAReason(string reason, string code) =>
        Assert.Equal(code, OpenWith().Withdraw(Brl(10), reason, Manager, T0).Error.Code);

    [Fact]
    public void Withdrawal_NeedsAnAuthorizer() =>
        Assert.Equal("cashier.authorizer_required", OpenWith().Withdraw(Brl(10), "cofre", Guid.Empty, T0).Error.Code);

    [Fact]
    public void Movements_AreRecordedWithTheirReason()
    {
        var s = OpenWith();
        s.Supply(Brl(30), " troco ", Manager, T0);
        s.Withdraw(Brl(50), "cofre", Manager, T0);

        Assert.Collection(s.Movements,
            m => { Assert.Equal(CashMovementKind.Supply, m.Kind); Assert.Equal("troco", m.Reason); },
            m => Assert.Equal(CashMovementKind.Withdrawal, m.Kind));
    }

    // ------------------------------------------------------------ conferência cega

    [Fact]
    public void ExpectedFigures_AreHiddenUntilTheOperatorDeclares()
    {
        var s = OpenWith();
        s.RecordPayment(PaymentMethod.Cash, Brl(40));
        s.BeginClosing();

        Assert.Empty(s.Counts); // nada revelado antes da contagem

        var counts = s.Declare(Declared((PaymentMethod.Cash, 138m)), T0).Value;

        var cash = Assert.Single(counts);
        Assert.Equal(140m, cash.Expected); // 100 de fundo + 40 de venda
        Assert.Equal(-2m, cash.Difference);
    }

    [Fact]
    public void TheCount_CannotBeRedoneAfterTheReveal()
    {
        // Depois de ver o esperado, uma segunda declaração só copiaria os números.
        var s = OpenWith();
        s.BeginClosing();
        s.Declare(Declared((PaymentMethod.Cash, 90m)), T0);

        Assert.Equal("cashier.already_counted", s.Declare(Declared((PaymentMethod.Cash, 100m)), T0).Error.Code);
    }

    [Fact]
    public void EveryMethodThatMoved_MustBeCounted()
    {
        // Omitir um meio esconderia a diferença dele: dinheiro sobrando, cartão faltando.
        var s = OpenWith();
        s.RecordPayment(PaymentMethod.Pix, Brl(80));
        s.BeginClosing();

        var r = s.Declare(Declared((PaymentMethod.Cash, 100m)), T0);
        Assert.Equal("cashier.count_incomplete", r.Error.Code);
        Assert.Contains("Pix", r.Error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Count_IsPerMethod_SoCompensatingDifferencesShowUp()
    {
        var s = OpenWith(opening: 0m);
        s.RecordPayment(PaymentMethod.Cash, Brl(300));
        s.RecordPayment(PaymentMethod.Debit, Brl(300));
        s.BeginClosing();

        // Total bate (600 = 600), mas por meio não: é o padrão clássico de desvio.
        var counts = s.Declare(Declared((PaymentMethod.Cash, 600m), (PaymentMethod.Debit, 0m)), T0).Value;

        Assert.Equal(0m, counts.Sum(c => c.Difference));
        Assert.All(counts, c => Assert.False(c.Balances));
    }

    [Fact]
    public void CannotDeclareBeforeClosing() =>
        Assert.Equal("cashier.session_not_closing", OpenWith().Declare(Declared((PaymentMethod.Cash, 100m)), T0).Error.Code);

    // ------------------------------------------------------------ fechamento

    [Fact]
    public void Close_RequiresTheCount()
    {
        var s = OpenWith();
        s.BeginClosing();

        Assert.Equal("cashier.not_counted", s.Close(tolerance: 5m, null, T0).Error.Code);
    }

    [Fact]
    public void DifferenceAboveTolerance_NeedsJustification_AndKeepsIt()
    {
        var s = OpenWith();
        s.BeginClosing();
        s.Declare(Declared((PaymentMethod.Cash, 80m)), T0); // faltam 20

        Assert.Equal("cashier.justification_required", s.Close(tolerance: 5m, "  ", T0).Error.Code);

        Assert.True(s.Close(tolerance: 5m, "troco errado no turno da manhã", T0.AddHours(8)).IsSuccess);
        Assert.Equal(CashSessionStatus.Closed, s.Status);
        Assert.Equal("troco errado no turno da manhã", s.Justification);
        var closed = Assert.IsType<CashSessionClosedEvent>(s.DomainEvents.Last());
        Assert.False(closed.AutoClosed);
        Assert.Equal(-20m, Assert.Single(closed.Counts).Difference); // registrada, nunca absorvida
    }

    [Fact]
    public void SmallDifference_ClosesWithoutJustification_ButIsStillRecorded()
    {
        var s = OpenWith();
        s.BeginClosing();
        s.Declare(Declared((PaymentMethod.Cash, 99.50m)), T0);

        Assert.True(s.Close(tolerance: 1m, null, T0).IsSuccess);
        Assert.Equal(-0.50m, Assert.Single(s.Counts).Difference);
    }

    [Fact]
    public void AutoClose_IsFlagged_AndNeverPassesForACountedClose()
    {
        var s = OpenWith();

        Assert.True(s.AutoClose(T0.AddHours(20)).IsSuccess);
        Assert.True(s.AutoClosed);
        Assert.Empty(s.Counts);
        Assert.True(Assert.IsType<CashSessionClosedEvent>(s.DomainEvents.Last()).AutoClosed);
    }

    [Fact]
    public void Reconcile_OnlyAfterClose_AndIsTerminal()
    {
        var s = OpenWith();
        Assert.Equal("cashier.session_not_closed", s.Reconcile(Manager).Error.Code);

        s.BeginClosing();
        s.Declare(Declared((PaymentMethod.Cash, 100m)), T0);
        s.Close(tolerance: 0m, null, T0);

        Assert.True(s.Reconcile(Manager).IsSuccess);
        Assert.Equal(CashSessionStatus.Reconciled, s.Status);
        Assert.True(s.AutoClose(T0).IsFailure);
    }

    [Fact]
    public void ARefund_LowersTheExpectedFigure_AndCashCannotLeaveAnEmptyDrawer()
    {
        var s = OpenWith(100m);

        Assert.Equal("cashier.insufficient_cash", s.RecordRefund(PaymentMethod.Cash, Brl(101)).Error.Code);
        Assert.True(s.RecordRefund(PaymentMethod.Cash, Brl(30)).IsSuccess);

        // 70 left in the drawer: a withdrawal of 71 is now refused, 70 is not.
        Assert.Equal("cashier.insufficient_cash", s.Withdraw(Brl(71), "cofre", Manager, T0).Error.Code);
        Assert.True(s.Withdraw(Brl(70), "cofre", Manager, T0).IsSuccess);
    }
}
