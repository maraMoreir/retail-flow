using RetailFlow.Cashier.Events;
using RetailFlow.SharedKernel;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.Results;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Cashier;

/// <summary>
/// One operator's shift on one till, from opening float to reconciled count.
///
/// This is what turns "the system recorded sales" into "the money adds up": who was
/// responsible for the till at 14:00, where a difference came from, whether a withdrawal
/// reached the safe. See docs/ADRs/ADR-0018-sessao-de-caixa.md.
///
/// Invariants enforced here rather than on the screen, so that a sale arriving from
/// offline sync or a correction script cannot get around them:
/// <list type="bullet">
/// <item>Sales and cash movements need an <see cref="CashSessionStatus.Open"/> session.</item>
/// <item>The count is blind: expected figures are not exposed until the operator has
/// declared, and the declaration happens once.</item>
/// <item>A withdrawal cannot take more cash than the drawer holds.</item>
/// <item>A difference is always recorded; above tolerance it needs a justification.</item>
/// </list>
///
/// One open session per terminal is a cross-aggregate rule and is enforced by the
/// database (<c>sessions_one_open_per_terminal_uk</c>), not here.
/// </summary>
public sealed class CashSession : AggregateRoot<CashSessionId>
{
    // Not readonly: EF Core assigns it when loading (persisted as jsonb, never exposed).
    private Dictionary<PaymentMethod, decimal> _expected = [];
    private readonly List<CashMovement> _movements = [];
    // Never null: EF Core materialises owned collections as empty lists, so "not counted
    // yet" cannot be encoded as null - it is CountedAt, explicit and persisted.
    private readonly List<ClosingCount> _counts = [];

    /// <summary>Dormant today - one chain - but on every aggregate root from day one (ADR-0014).</summary>
    public TenantId Tenant { get; private set; }

    public StoreId Store { get; private set; }

    public RegisterId Register { get; private set; }

    public Guid OperatorId { get; private set; }

    /// <summary>The accounting day this shift belongs to - resolved by the caller, never the clock.</summary>
    public BusinessDate BusinessDate { get; private set; }

    public Money OpeningFloat { get; private set; } = null!;

    public CashSessionStatus Status { get; private set; }

    public DateTimeOffset OpenedAt { get; private set; }

    public DateTimeOffset? ClosedAt { get; private set; }

    /// <summary>Closed by timeout, not by a counted close. Never confused with one.</summary>
    public bool AutoClosed { get; private set; }

    public string? Justification { get; private set; }

    /// <summary>When the blind count was declared. Null until then; set once.</summary>
    public DateTimeOffset? CountedAt { get; private set; }

    public IReadOnlyList<CashMovement> Movements => _movements.AsReadOnly();

    /// <summary>Empty until the operator declares - that is what makes the count blind.</summary>
    public IReadOnlyList<ClosingCount> Counts => _counts.AsReadOnly();

    private Currency Currency => OpeningFloat.Currency;

    private CashSession(CashSessionId id) : base(id)
    {
    }

    // EF Core
    private CashSession()
    {
    }

    public static CashSession Open(
        CashSessionId id, TenantId tenant, StoreId store, RegisterId register, Guid operatorId,
        BusinessDate businessDate, Money openingFloat, DateTimeOffset openedAt)
    {
        ArgumentNullException.ThrowIfNull(openingFloat);
        if (operatorId == Guid.Empty)
        {
            throw new ArgumentException("An open session needs an operator.", nameof(operatorId));
        }

        var session = new CashSession(id)
        {
            Tenant = tenant,
            Store = store,
            Register = register,
            OperatorId = operatorId,
            BusinessDate = businessDate,
            OpeningFloat = openingFloat,
            Status = CashSessionStatus.Open,
            OpenedAt = openedAt,
        };

        // The float is cash already in the drawer.
        session._expected[PaymentMethod.Cash] = openingFloat.Amount;
        session.Raise(new CashSessionOpenedEvent(id, store, register, operatorId, businessDate, openingFloat));
        return session;
    }

    /// <summary>Guard used by Sales before ringing anything up: no open session, no sale.</summary>
    public Result EnsureAcceptsSales() =>
        Status == CashSessionStatus.Open ? Result.Success() : Result.Failure(CashierErrors.NotOpen(Status));

    /// <summary>A payment taken during the shift. Feeds the expected figure for its method.</summary>
    public Result RecordPayment(PaymentMethod method, Money amount)
    {
        ArgumentNullException.ThrowIfNull(amount);
        if (Status != CashSessionStatus.Open) return Result.Failure(CashierErrors.NotOpen(Status));
        if (amount.Currency != Currency) return Result.Failure(CashierErrors.CurrencyMismatch);
        if (amount.Amount == 0m) return Result.Failure(CashierErrors.ZeroAmount);

        _expected[method] = ExpectedFor(method) + amount.Amount;
        return Result.Success();
    }

    /// <summary>
    /// A refund handed back during the shift (a return, ADR-0017). Lowers the expected
    /// figure of its method, so the blind count still adds up; cash cannot leave a drawer
    /// that does not hold it.
    /// </summary>
    public Result RecordRefund(PaymentMethod method, Money amount)
    {
        ArgumentNullException.ThrowIfNull(amount);
        if (Status != CashSessionStatus.Open) return Result.Failure(CashierErrors.NotOpen(Status));
        if (amount.Currency != Currency) return Result.Failure(CashierErrors.CurrencyMismatch);
        if (amount.Amount <= 0m) return Result.Failure(CashierErrors.ZeroAmount);

        var expected = ExpectedFor(method);
        if (method == PaymentMethod.Cash && amount.Amount > expected) return Result.Failure(CashierErrors.InsufficientCash(expected));

        _expected[method] = expected - amount.Amount;
        return Result.Success();
    }

    /// <summary>Sangria. Cannot take more than the drawer holds.</summary>
    public Result Withdraw(Money amount, string reason, Guid authorizedBy, DateTimeOffset at)
    {
        var invalid = ValidateMovement(amount, reason, authorizedBy);
        if (invalid is not null) return Result.Failure(invalid);

        var cash = ExpectedFor(PaymentMethod.Cash);
        if (amount.Amount > cash) return Result.Failure(CashierErrors.InsufficientCash(cash));

        _expected[PaymentMethod.Cash] = cash - amount.Amount;
        return Record(new CashMovement(CashMovementKind.Withdrawal, amount, reason.Trim(), authorizedBy, at));
    }

    /// <summary>Suprimento: change put into the drawer.</summary>
    public Result Supply(Money amount, string reason, Guid authorizedBy, DateTimeOffset at)
    {
        var invalid = ValidateMovement(amount, reason, authorizedBy);
        if (invalid is not null) return Result.Failure(invalid);

        _expected[PaymentMethod.Cash] = ExpectedFor(PaymentMethod.Cash) + amount.Amount;
        return Record(new CashMovement(CashMovementKind.Supply, amount, reason.Trim(), authorizedBy, at));
    }

    /// <summary>Stops sales on this session; the next step is the blind count.</summary>
    public Result BeginClosing()
    {
        if (Status != CashSessionStatus.Open) return Result.Failure(CashierErrors.NotOpen(Status));
        Status = CashSessionStatus.Closing;
        return Result.Success();
    }

    /// <summary>
    /// The blind count. The operator declares what was counted per method, and only then
    /// are the expected figures revealed, in the returned counts. It can happen once: after
    /// the reveal, a second declaration would just copy the expected numbers back.
    /// </summary>
    public Result<IReadOnlyList<ClosingCount>> Declare(IReadOnlyDictionary<PaymentMethod, decimal> declared, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(declared);
        if (Status != CashSessionStatus.Closing)
            return Result.Failure<IReadOnlyList<ClosingCount>>(CashierErrors.NotClosing(Status));
        if (CountedAt is not null)
            return Result.Failure<IReadOnlyList<ClosingCount>>(CashierErrors.AlreadyCounted);
        if (declared.Values.Any(v => v < 0m))
            return Result.Failure<IReadOnlyList<ClosingCount>>(CashierErrors.NegativeDeclaration);

        // Every method that moved must be counted - a missing one would hide its difference.
        var missing = _expected.Where(e => e.Value != 0m && !declared.ContainsKey(e.Key)).Select(e => e.Key.ToString()).ToList();
        if (missing.Count > 0)
            return Result.Failure<IReadOnlyList<ClosingCount>>(CashierErrors.MissingMethods(missing));

        _counts.AddRange(declared.Keys.Union(_expected.Keys)
            .OrderBy(m => m)
            .Select(m => new ClosingCount(m, declared.GetValueOrDefault(m), ExpectedFor(m))));
        CountedAt = at;

        return Result.Success<IReadOnlyList<ClosingCount>>(_counts.AsReadOnly());
    }

    /// <summary>
    /// Closes a counted session. Differences are never absorbed: if any exceeds
    /// <paramref name="tolerance"/>, a justification is required and stays on record.
    /// </summary>
    public Result Close(decimal tolerance, string? justification, DateTimeOffset at)
    {
        if (Status != CashSessionStatus.Closing) return Result.Failure(CashierErrors.NotClosing(Status));
        if (CountedAt is null) return Result.Failure(CashierErrors.NotCounted);
        if (tolerance < 0m) throw new ArgumentOutOfRangeException(nameof(tolerance), tolerance, "Tolerance cannot be negative.");

        if (_counts.Any(c => c.RequiresJustification(tolerance)) && string.IsNullOrWhiteSpace(justification))
            return Result.Failure(CashierErrors.JustificationRequired);

        Justification = string.IsNullOrWhiteSpace(justification) ? null : justification.Trim();
        Status = CashSessionStatus.Closed;
        ClosedAt = at;
        Raise(new CashSessionClosedEvent(Id, _counts.AsReadOnly(), AutoClosed: false, Justification));
        return Result.Success();
    }

    /// <summary>
    /// A till left open past the limit. Closed without a count, and flagged as such - an
    /// automatic close must never pass for a counted one.
    /// </summary>
    public Result AutoClose(DateTimeOffset at)
    {
        if (Status is not (CashSessionStatus.Open or CashSessionStatus.Closing))
            return Result.Failure(CashierErrors.NotOpen(Status));

        Status = CashSessionStatus.Closed;
        AutoClosed = true;
        ClosedAt = at;
        Raise(new CashSessionClosedEvent(Id, Counts, AutoClosed: true, Justification: null));
        return Result.Success();
    }

    /// <summary>A manager confirms the closed session. Terminal state.</summary>
    public Result Reconcile(Guid managerId)
    {
        if (managerId == Guid.Empty) throw new ArgumentException("Reconciliation needs a manager.", nameof(managerId));
        if (Status != CashSessionStatus.Closed) return Result.Failure(CashierErrors.NotClosed(Status));

        Status = CashSessionStatus.Reconciled;
        Raise(new CashSessionReconciledEvent(Id, managerId));
        return Result.Success();
    }

    private decimal ExpectedFor(PaymentMethod method) => _expected.GetValueOrDefault(method);

    private Error? ValidateMovement(Money amount, string reason, Guid authorizedBy)
    {
        ArgumentNullException.ThrowIfNull(amount);
        if (Status != CashSessionStatus.Open) return CashierErrors.NotOpen(Status);
        if (amount.Currency != Currency) return CashierErrors.CurrencyMismatch;
        if (amount.Amount == 0m) return CashierErrors.ZeroAmount;
        if (string.IsNullOrWhiteSpace(reason)) return CashierErrors.ReasonRequired;
        if (authorizedBy == Guid.Empty) return CashierErrors.AuthorizerRequired;
        return null;
    }

    private Result Record(CashMovement movement)
    {
        _movements.Add(movement);
        Raise(new CashMovementRecordedEvent(Id, movement));
        return Result.Success();
    }

    /// <summary>
    /// The full state, for stores that keep the aggregate as a document (the Store Edge's
    /// SQLite). Includes the expected figures: they are hidden from the operator, not
    /// from persistence - a reload must not reset the blind count.
    /// </summary>
    public CashSessionSnapshot ToSnapshot() => new(
        Id, Tenant, Store, Register, OperatorId, BusinessDate, OpeningFloat.Amount, OpeningFloat.Currency, Status, OpenedAt,
        ClosedAt, AutoClosed, Justification, CountedAt, new Dictionary<PaymentMethod, decimal>(_expected), [.. _movements], [.. _counts]);

    public static CashSession Restore(CashSessionSnapshot state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var session = new CashSession(state.Id)
        {
            Tenant = state.Tenant,
            Store = state.Store,
            Register = state.Register,
            OperatorId = state.OperatorId,
            BusinessDate = state.BusinessDate,
            OpeningFloat = new Money(state.OpeningFloat, state.Currency),
            Status = state.Status,
            OpenedAt = state.OpenedAt,
            ClosedAt = state.ClosedAt,
            AutoClosed = state.AutoClosed,
            Justification = state.Justification,
            CountedAt = state.CountedAt,
            _expected = new Dictionary<PaymentMethod, decimal>(state.Expected),
        };
        session._movements.AddRange(state.Movements);
        session._counts.AddRange(state.Counts);
        return session;
    }
}

public sealed record CashSessionSnapshot(
    CashSessionId Id,
    TenantId Tenant,
    StoreId Store,
    RegisterId Register,
    Guid OperatorId,
    BusinessDate BusinessDate,
    decimal OpeningFloat,
    Currency Currency,
    CashSessionStatus Status,
    DateTimeOffset OpenedAt,
    DateTimeOffset? ClosedAt,
    bool AutoClosed,
    string? Justification,
    DateTimeOffset? CountedAt,
    IReadOnlyDictionary<PaymentMethod, decimal> Expected,
    IReadOnlyList<CashMovement> Movements,
    IReadOnlyList<ClosingCount> Counts);
