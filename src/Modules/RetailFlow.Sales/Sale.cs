using RetailFlow.Cashier;
using RetailFlow.Payments;
using RetailFlow.Sales.Events;
using RetailFlow.SharedKernel;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.Results;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreCatalog.Pricing;

namespace RetailFlow.Sales;

/// <summary>
/// A sale at one till.
///
/// Identity is twofold. <see cref="Entity{TId}.Id"/> is technical - what idempotency and
/// other modules refer to. <see cref="Key"/> is the business identity: store, business
/// date, register and the register's own sequence - unique without any coordination
/// between registers, because each one counts only its own sales.
///
/// The sale belongs to the cash session it started in (ADR-0018): it takes tenant,
/// store, register, business date, operator and currency from the session, and cannot
/// start without one that accepts sales.
///
/// Money rules, all enforced here rather than at the till:
/// <list type="bullet">
/// <item>a line is quantity × unit price rounded once to cents; discounts never exceed what they discount;</item>
/// <item>a cancelled line stays, flagged, and drops out of the totals;</item>
/// <item>a sale-level discount is split across lines to the cent (<see cref="DiscountAllocation"/>), because NFC-e carries it per item;</item>
/// <item>change is only ever given in cash - card, Pix and voucher cannot exceed what is owed.</item>
/// </list>
/// </summary>
public sealed class Sale : AggregateRoot<SaleId>
{
    private readonly List<SaleLine> _lines = [];
    private readonly List<SalePayment> _payments = [];

    public TenantId Tenant { get; private set; }

    public StoreId Store { get; private set; }

    public RegisterId Register { get; private set; }

    public BusinessDate BusinessDate { get; private set; }

    /// <summary>The register's own sequence number for this sale.</summary>
    public long Sequence { get; private set; }

    public CashSessionId Session { get; private set; }

    public Guid OperatorId { get; private set; }

    public Currency Currency { get; private set; }

    public SaleStatus Status { get; private set; }

    /// <summary>Set when the sale is the new half of an exchange (ADR-0017): the return sharing this id paid for it in store credit.</summary>
    public Guid? ExchangeId { get; private set; }

    public DateTimeOffset StartedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public DateTimeOffset? CancelledAt { get; private set; }

    public string? CancellationReason { get; private set; }

    /// <summary>Discount on the whole sale, before it is split across lines.</summary>
    public Money SaleDiscount { get; private set; } = null!;

    public IReadOnlyList<SaleLine> Lines => _lines.AsReadOnly();

    public IReadOnlyList<SalePayment> Payments => _payments.AsReadOnly();

    public TransactionKey Key => TransactionKey.From(Tenant, Store, BusinessDate, Register, Sequence);

    private IEnumerable<SaleLine> ActiveLines => _lines.Where(l => !l.Cancelled);

    public Money Gross => Sum(ActiveLines.Select(l => l.Gross));

    public Money LineDiscounts => Sum(ActiveLines.Select(l => l.LineDiscount));

    /// <summary>What the customer owes.</summary>
    public Money Total => Gross - LineDiscounts - SaleDiscount;

    public Money Paid => Sum(_payments.Select(p => p.Amount));

    /// <summary>Cash handed back. Only cash overpays, so change never exceeds the cash taken.</summary>
    public Money Change => Paid.Amount > Total.Amount ? Paid - Total : Money.Zero(Currency);

    private Sale(SaleId id) : base(id)
    {
    }

    // EF Core
    private Sale()
    {
    }

    public static Result<Sale> Start(SaleId id, CashSession session, long sequence, DateTimeOffset at, Guid? exchangeId = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        var accepts = session.EnsureAcceptsSales();
        if (accepts.IsFailure) return Result.Failure<Sale>(accepts.Error);
        if (sequence <= 0) return Result.Failure<Sale>(SalesErrors.InvalidSequence);

        var currency = session.OpeningFloat.Currency;
        var sale = new Sale(id)
        {
            Tenant = session.Tenant,
            Store = session.Store,
            Register = session.Register,
            BusinessDate = session.BusinessDate,
            Sequence = sequence,
            Session = session.Id,
            ExchangeId = exchangeId,
            OperatorId = session.OperatorId,
            Currency = currency,
            Status = SaleStatus.Open,
            StartedAt = at,
            SaleDiscount = Money.Zero(currency),
        };
        sale.Raise(new SaleStarted(id.Value, sale.Key, session.Id.Value));
        return sale;
    }

    public Result<SaleLine> AddLine(ProductCode product, Quantity quantity, UnitPrice unitPrice, Money? lineDiscount = null, PricingContext? pricing = null)
    {
        ArgumentNullException.ThrowIfNull(product);
        var open = EnsureOpen();
        if (open.IsFailure) return Result.Failure<SaleLine>(open.Error);
        if (unitPrice.Currency != Currency) return Result.Failure<SaleLine>(SalesErrors.CurrencyMismatch);

        var discount = lineDiscount ?? Money.Zero(Currency);
        if (discount.Currency != Currency) return Result.Failure<SaleLine>(SalesErrors.CurrencyMismatch);
        if (discount.Amount > unitPrice.Total(quantity).Amount) return Result.Failure<SaleLine>(SalesErrors.DiscountExceedsLine);

        var line = new SaleLine(_lines.Count + 1, product, quantity, unitPrice, discount, pricing);
        _lines.Add(line);
        return line;
    }

    public Result CancelLine(int number, string reason)
    {
        var open = EnsureOpen();
        if (open.IsFailure) return open;
        if (string.IsNullOrWhiteSpace(reason)) return Result.Failure(SalesErrors.ReasonRequired);

        var line = _lines.SingleOrDefault(l => l.Number == number);
        if (line is null) return Result.Failure(SalesErrors.LineNotFound(number));
        if (line.Cancelled) return Result.Failure(SalesErrors.LineAlreadyCancelled(number));

        line.Cancel(reason.Trim());
        return EnsureDiscountStillFits();
    }

    public Result ApplyDiscount(Money discount)
    {
        ArgumentNullException.ThrowIfNull(discount);
        var open = EnsureOpen();
        if (open.IsFailure) return open;
        if (discount.Currency != Currency) return Result.Failure(SalesErrors.CurrencyMismatch);
        if (discount.Amount > (Gross - LineDiscounts).Amount) return Result.Failure(SalesErrors.DiscountExceedsSale);

        SaleDiscount = discount;
        return Result.Success();
    }

    public Result AddPayment(PaymentMethod method, Money amount, TefReference? tef = null)
    {
        ArgumentNullException.ThrowIfNull(amount);
        var open = EnsureOpen();
        if (open.IsFailure) return open;
        if (amount.Currency != Currency) return Result.Failure(SalesErrors.CurrencyMismatch);
        if (amount.Amount == 0m) return Result.Failure(SalesErrors.ZeroPayment);
        if (SalePayment.RequiresTef(method) && tef is null) return Result.Failure(SalesErrors.TefRequired(method.ToString()));

        if (method != PaymentMethod.Cash)
        {
            var nonCash = Sum(_payments.Where(p => p.Method != PaymentMethod.Cash).Select(p => p.Amount)) + amount;
            if (nonCash.Amount > Total.Amount) return Result.Failure(SalesErrors.ChangeOnlyFromCash);
        }

        _payments.Add(new SalePayment(method, amount, tef));
        return Result.Success();
    }

    /// <summary>Adds a line exactly as the price resolver priced it, keeping why.</summary>
    public Result<SaleLine> AddPricedLine(PricedLine priced)
    {
        ArgumentNullException.ThrowIfNull(priced);
        return AddLine(priced.Product, priced.Quantity, priced.UnitPrice, priced.Discount, priced.Context);
    }

    public Result Complete(DateTimeOffset at)
    {
        var open = EnsureOpen();
        if (open.IsFailure) return open;

        var active = ActiveLines.ToList();
        if (active.Count == 0) return Result.Failure(SalesErrors.NoLines);
        if (Total.Amount <= 0m) return Result.Failure(SalesErrors.NothingToCharge);
        if (Paid.Amount < Total.Amount) return Result.Failure(SalesErrors.Underpaid(Total.Amount - Paid.Amount));

        // A late change (a line cancelled after a card was taken) can leave non-cash
        // payments above the total; the rule is checked again at the end, not just on entry.
        var nonCash = Sum(_payments.Where(p => p.Method != PaymentMethod.Cash).Select(p => p.Amount));
        if (nonCash.Amount > Total.Amount) return Result.Failure(SalesErrors.ChangeOnlyFromCash);

        var shares = DiscountAllocation.Allocate(SaleDiscount.Amount, [.. active.Select(l => (l.Gross - l.LineDiscount).Amount)]);
        for (var i = 0; i < active.Count; i++)
        {
            active[i].Allocate(new Money(shares[i], Currency));
        }

        Status = SaleStatus.Completed;
        CompletedAt = at;
        Raise(new SaleCompleted(
            Id.Value,
            Key,
            Session.Value,
            Currency,
            Gross.Amount,
            (LineDiscounts + SaleDiscount).Amount,
            Total.Amount,
            Change.Amount,
            [.. active.Select(l => new SaleLineItem(
                l.Number, l.Product.Value, l.Quantity.Value, l.UnitPrice.Value,
                (l.LineDiscount + l.AllocatedDiscount).Amount, l.Net.Amount))],
            [.. _payments.Select(p => new SalePaymentItem(
                p.Method, p.Amount.Amount, p.Tef?.AcquirerNsu, p.Tef?.ConcentratorTransactionId))]));
        return Result.Success();
    }

    /// <summary>
    /// Only while open. A completed sale already has (or is getting) a fiscal document;
    /// undoing it is a fiscal cancellation or a return, not this (ADR-0017).
    /// </summary>
    public Result Cancel(string reason, DateTimeOffset at)
    {
        if (Status == SaleStatus.Completed) return Result.Failure(SalesErrors.AlreadyCompleted);
        var open = EnsureOpen();
        if (open.IsFailure) return open;
        if (string.IsNullOrWhiteSpace(reason)) return Result.Failure(SalesErrors.ReasonRequired);

        Status = SaleStatus.Cancelled;
        CancelledAt = at;
        CancellationReason = reason.Trim();
        Raise(new SaleCancelled(Id.Value, Key, CancellationReason));
        return Result.Success();
    }

    /// <summary>
    /// Rebuilds a stored sale. Persistence keeps its own row model (the aggregate's value
    /// objects do not map cleanly to columns), and this is the only way back in: no rule
    /// is re-run - what is stored was valid when it was stored - and no event is raised.
    /// </summary>
    public static Sale Restore(SaleSnapshot state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var sale = new Sale(state.Id)
        {
            Tenant = state.Tenant,
            Store = state.Store,
            Register = state.Register,
            BusinessDate = state.BusinessDate,
            Sequence = state.Sequence,
            Session = state.Session,
            ExchangeId = state.ExchangeId,
            OperatorId = state.OperatorId,
            Currency = state.Currency,
            Status = state.Status,
            StartedAt = state.StartedAt,
            CompletedAt = state.CompletedAt,
            CancelledAt = state.CancelledAt,
            CancellationReason = state.CancellationReason,
            SaleDiscount = new Money(state.SaleDiscount, state.Currency),
        };

        foreach (var l in state.Lines.OrderBy(l => l.Number))
        {
            var line = new SaleLine(l.Number, new ProductCode(l.Product), Quantity.Of(l.Quantity),
                UnitPrice.Of(l.UnitPrice, state.Currency), new Money(l.LineDiscount, state.Currency), l.Pricing);
            line.Allocate(new Money(l.AllocatedDiscount, state.Currency));
            if (l.Cancelled) line.Cancel(l.CancellationReason ?? string.Empty);
            sale._lines.Add(line);
        }

        sale._payments.AddRange(state.Payments);
        return sale;
    }

    /// <summary>The full state, for stores that keep the aggregate as a document (the Store Edge).</summary>
    public SaleSnapshot ToSnapshot() => new(
        Id, Tenant, Store, Register, BusinessDate, Sequence, Session, OperatorId, Currency, Status, StartedAt, CompletedAt, CancelledAt,
        CancellationReason, SaleDiscount.Amount,
        [.. _lines.Select(l => new SaleLineSnapshot(l.Number, l.Product.Value, l.Quantity.Value, l.UnitPrice.Value, l.LineDiscount.Amount,
            l.AllocatedDiscount.Amount, l.Cancelled, l.CancellationReason, l.Pricing))],
        [.. _payments],
        ExchangeId);

    private Result EnsureOpen() =>
        Status == SaleStatus.Open ? Result.Success() : Result.Failure(SalesErrors.NotOpen(Status));

    private Result EnsureDiscountStillFits()
    {
        // Cancelling a line can shrink the sale below its discount; cap it rather than
        // leave a total that would go negative.
        var room = Gross - LineDiscounts;
        if (SaleDiscount.Amount > room.Amount) SaleDiscount = room;
        return Result.Success();
    }

    private Money Sum(IEnumerable<Money> amounts) =>
        amounts.Aggregate(Money.Zero(Currency), (acc, m) => acc + m);
}
