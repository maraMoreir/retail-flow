using RetailFlow.Payments;
using RetailFlow.Returns.Events;
using RetailFlow.Sales;
using RetailFlow.SharedKernel;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.Results;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Returns;

public readonly record struct ReturnId(Guid Value)
{
    public static ReturnId New() => new(Guid.CreateVersion7());

    public static ReturnId From(Guid value) => value == Guid.Empty
        ? throw new ArgumentException("ReturnId cannot be empty.", nameof(value))
        : new ReturnId(value);

    public override string ToString() => Value.ToString();
}

public enum ReturnStatus
{
    /// <summary>Items are being added at the counter.</summary>
    Open,

    /// <summary>Above the approval limit: waits for a manager. Nothing has moved yet.</summary>
    AwaitingApproval,

    /// <summary>Within the limit or approved: ready to refund, move stock and issue the document.</summary>
    Approved,

    /// <summary>Final. Stock, refund and fiscal document follow from <see cref="ReturnCompleted"/>.</summary>
    Completed,

    /// <summary>Given up before completing; nothing to compensate.</summary>
    Abandoned,
}

/// <summary>What came back, from which line of the original sale, and why.</summary>
public sealed record ReturnItem(int SaleLine, ProductCode Product, Quantity Quantity, ReturnReason Reason, Money Refund)
{
    public bool ToQuarantine => ReturnPolicy.GoesToQuarantine(Reason);
}

/// <summary>Where the refund goes: back to the tender it was paid with.</summary>
public sealed record RefundShare(int PaymentIndex, PaymentMethod Method, Money Amount, TefReference? Tef);

/// <summary>
/// What earlier returns on the same sale already took. Loaded with the sale by whoever
/// starts a return, and checked again on write (the repository serialises returns per
/// sale), because "return of a return" is an invariant, not a screen rule (ADR-0017).
/// </summary>
public sealed record ReturnHistory(IReadOnlyDictionary<int, decimal> ReturnedByLine, IReadOnlyDictionary<int, decimal> RefundedByPayment)
{
    public static readonly ReturnHistory None = new(new Dictionary<int, decimal>(), new Dictionary<int, decimal>());

    public decimal Returned(int line) => ReturnedByLine.GetValueOrDefault(line);

    public decimal Refunded(int payment) => RefundedByPayment.GetValueOrDefault(payment);
}

/// <summary>Commercial policy: configurable per network, distinct from the fiscal deadline.</summary>
public sealed record ReturnSettings(int RegretWindowDays, decimal ApprovalLimit)
{
    public static readonly ReturnSettings Default = new(RegretWindowDays: 30, ApprovalLimit: 200m);
}

/// <summary>
/// A return - its own aggregate, never a negative sale (ADR-0017). Sales stay a sum of
/// positive amounts; a return has its own life, its own approval and its own fiscal
/// document.
/// <list type="bullet">
/// <item>partial is the normal case: by sale line and quantity, never above what was sold minus what earlier returns took;</item>
/// <item>the reason is typed - it feeds quality indicators - and a defect sends the item to quarantine, not to sellable stock;</item>
/// <item>the refund of a line is its share of what was actually paid for it (line and sale discounts included), never the shelf price;</item>
/// <item>above the approval limit a manager - not the operator who opened it - must approve; nothing is refunded automatically;</item>
/// <item>the refund goes back to the original tenders, electronic first (traceable, reversible at the acquirer), cash last.</item>
/// </list>
/// An exchange is not a type: it is a return and a new sale sharing an exchange id.
/// </summary>
public sealed class Return : AggregateRoot<ReturnId>
{
    private readonly List<ReturnItem> _items = [];
    private Sale _sale = null!;
    private ReturnHistory _history = ReturnHistory.None;

    private Return(ReturnId id) : base(id)
    {
    }

    public TenantId Tenant { get; private set; }

    public StoreId Store { get; private set; }

    public Guid SaleId { get; private set; }

    public TransactionKey SaleKey { get; private set; }

    public Guid? ExchangeId { get; private set; }

    public Guid OperatorId { get; private set; }

    public Guid? ApprovedBy { get; private set; }

    public ReturnStatus Status { get; private set; }

    public Currency Currency { get; private set; }

    public DateTimeOffset OpenedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public IReadOnlyList<ReturnItem> Items => _items.AsReadOnly();

    public Money Total => _items.Aggregate(Money.Zero(Currency), (sum, i) => sum + i.Refund);

    public static Result<Return> Start(
        ReturnId id, Sale sale, ReturnHistory history, Guid operatorId, DateTimeOffset at, Guid? exchangeId = null)
    {
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentNullException.ThrowIfNull(history);
        if (sale.Status != SaleStatus.Completed) return Result.Failure<Return>(ReturnErrors.SaleNotCompleted(sale.Status));

        var started = new Return(id)
        {
            Tenant = sale.Tenant,
            Store = sale.Store,
            SaleId = sale.Id.Value,
            SaleKey = sale.Key,
            ExchangeId = exchangeId,
            OperatorId = operatorId,
            Currency = sale.Currency,
            Status = ReturnStatus.Open,
            OpenedAt = at,
            _sale = sale,
            _history = history,
        };
        return Result.Success(started);
    }

    public Result<ReturnItem> AddItem(int saleLine, Quantity quantity, ReturnReason reason, ReturnSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Status != ReturnStatus.Open) return Result.Failure<ReturnItem>(ReturnErrors.NotOpen(Status));
        if (!Enum.IsDefined(reason)) return Result.Failure<ReturnItem>(ReturnErrors.ReasonRequired);

        var line = _sale.Lines.FirstOrDefault(l => l.Number == saleLine);
        if (line is null || line.Cancelled) return Result.Failure<ReturnItem>(ReturnErrors.LineNotSold(saleLine));

        // Regret is a commercial courtesy with a deadline; a defect or a warranty claim is
        // a consumer right (CDC art. 18 and 26) that the store's window cannot shorten.
        if (reason == ReturnReason.Regret && OpenedAt > _sale.CompletedAt!.Value.AddDays(settings.RegretWindowDays))
        {
            return Result.Failure<ReturnItem>(ReturnErrors.WindowClosed(settings.RegretWindowDays));
        }

        var alreadyHere = _items.Where(i => i.SaleLine == saleLine).Sum(i => i.Quantity.Value);
        if (!ReturnPolicy.CanReturn(line.Quantity.Value, _history.Returned(saleLine) + alreadyHere, quantity.Value))
        {
            return Result.Failure<ReturnItem>(ReturnErrors.MoreThanSold(saleLine, line.Quantity.Value - _history.Returned(saleLine) - alreadyHere));
        }

        var item = new ReturnItem(saleLine, line.Product, quantity, reason, RefundFor(line, quantity, alreadyHere));
        _items.Add(item);
        return Result.Success(item);
    }

    /// <summary>Closes the counter part: within the limit it is approved at once, above it it waits for a manager.</summary>
    public Result Submit(ReturnSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (Status != ReturnStatus.Open) return Result.Failure(ReturnErrors.NotOpen(Status));
        if (_items.Count == 0) return Result.Failure(ReturnErrors.NoItems);

        Status = Total.Amount > settings.ApprovalLimit ? ReturnStatus.AwaitingApproval : ReturnStatus.Approved;
        return Result.Success();
    }

    public Result Approve(Guid managerId)
    {
        if (Status != ReturnStatus.AwaitingApproval) return Result.Failure(ReturnErrors.NotAwaitingApproval(Status));
        if (managerId == OperatorId) return Result.Failure(ReturnErrors.SelfApproval);

        ApprovedBy = managerId;
        Status = ReturnStatus.Approved;
        return Result.Success();
    }

    public Result Complete(DateTimeOffset at)
    {
        if (Status != ReturnStatus.Approved) return Result.Failure(ReturnErrors.NotApproved(Status));

        Status = ReturnStatus.Completed;
        CompletedAt = at;
        Raise(new ReturnCompleted(
            Id.Value, SaleId, SaleKey, ExchangeId, Currency, Total.Amount,
            [.. _items.Select(i => new ReturnedItem(i.SaleLine, i.Product.Value, i.Quantity.Value, i.Reason, i.ToQuarantine, i.Refund.Amount))],
            [.. RefundPlan().Select(r => new RefundItem(r.PaymentIndex, r.Method, r.Amount.Amount, r.Tef?.AcquirerNsu, r.Tef?.ConcentratorTransactionId))]));
        return Result.Success();
    }

    public Result Abandon()
    {
        if (Status is ReturnStatus.Completed or ReturnStatus.Abandoned) return Result.Failure(ReturnErrors.NotOpen(Status));
        Status = ReturnStatus.Abandoned;
        return Result.Success();
    }

    /// <summary>
    /// Electronic tenders first, each up to what is left of it after earlier refunds;
    /// cash last, net of the change given. The plan always covers the total, because a
    /// line's refund is never more than what was paid for it.
    /// </summary>
    public IReadOnlyList<RefundShare> RefundPlan()
    {
        var remaining = Total.Amount;
        var plan = new List<RefundShare>();
        var payments = _sale.Payments.Select((p, i) => (Payment: p, Index: i)).ToList();
        foreach (var (payment, index) in payments.OrderBy(p => p.Payment.Method == PaymentMethod.Cash ? 1 : 0))
        {
            if (remaining <= 0m) break;
            var paid = payment.Method == PaymentMethod.Cash ? payment.Amount.Amount - _sale.Change.Amount : payment.Amount.Amount;
            var available = paid - _history.Refunded(index);
            if (available <= 0m) continue;
            var share = Math.Min(available, remaining);
            plan.Add(new RefundShare(index, payment.Method, new Money(share, Currency), payment.Tef));
            remaining -= share;
        }

        return plan;
    }

    /// <summary>
    /// The share of what was paid for the line, to the cent. The last unit of a line
    /// takes whatever rounding left, so returning a line piece by piece adds up exactly to
    /// returning it at once.
    /// </summary>
    private Money RefundFor(SaleLine line, Quantity quantity, decimal alreadyHere)
    {
        var returnedBefore = _history.Returned(line.Number) + alreadyHere;
        var after = returnedBefore + quantity.Value;
        var net = line.Net.Amount;
        var refundedBefore = Math.Round(net * returnedBefore / line.Quantity.Value, 2, MidpointRounding.AwayFromZero);
        var refundedAfter = after == line.Quantity.Value ? net : Math.Round(net * after / line.Quantity.Value, 2, MidpointRounding.AwayFromZero);
        return new Money(refundedAfter - refundedBefore, Currency);
    }
}

public static class ReturnErrors
{
    public static Error SaleNotCompleted(SaleStatus status) => Error.Conflict(
        "returns.sale_not_completed", $"Only a completed sale can be returned; this one is {status}. An open sale is cancelled, not returned.");

    public static Error NotOpen(ReturnStatus status) => Error.Conflict("returns.not_open", $"The return is {status}.");

    public static Error NotAwaitingApproval(ReturnStatus status) => Error.Conflict("returns.not_awaiting_approval", $"The return is {status}.");

    public static Error NotApproved(ReturnStatus status) => Error.Conflict("returns.not_approved", $"The return is {status}; it needs approval before it completes.");

    public static Error LineNotSold(int line) => Error.NotFound("returns.line_not_sold", $"Line {line} is not a sold line of this sale.");

    public static Error MoreThanSold(int line, decimal left) => Error.Conflict(
        "returns.more_than_sold", $"Line {line} has {left:0.####} left to return.");

    public static Error WindowClosed(int days) => Error.Conflict(
        "returns.window_closed", $"Returns for regret are accepted up to {days} days after the sale.");

    public static readonly Error ReasonRequired = Error.Validation("returns.reason_required", "A return needs a typed reason.");

    public static readonly Error NoItems = Error.Validation("returns.no_items", "A return needs at least one item.");

    public static readonly Error SelfApproval = Error.Forbidden(
        "returns.self_approval", "The operator who opened the return cannot approve it.");
}
