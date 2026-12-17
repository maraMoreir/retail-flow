using RetailFlow.SharedKernel;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.Results;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Payments;

public readonly record struct PaymentTransactionId(Guid Value)
{
    public static PaymentTransactionId New() => new(Guid.CreateVersion7());

    public override string ToString() => Value.ToString();
}

public enum PaymentStatus
{
    Pending,
    Approved,
    Declined,
    Refunded,

    /// <summary>The acquirer refused the refund. Needs a human: compensation is not guaranteed (ADR-0016).</summary>
    RefundFailed,
}

/// <summary>
/// Money that moved - or tried to - for a sale or a return. Other modules keep only its
/// id: Payments is a leaf (ADR-0022) and knows sales and returns by reference.
///
/// Card and voucher carry the TEF reference with both ids. The concentrator's is the one
/// a refund is issued against; the acquirer NSU is what the acquirer's statement shows.
/// Both are unique per tenant and business date in the database, so the same
/// authorization can never be recorded twice.
/// </summary>
public sealed class PaymentTransaction : AggregateRoot<PaymentTransactionId>
{
    public TenantId Tenant { get; private set; }

    public BusinessDate BusinessDate { get; private set; }

    public Guid? SaleId { get; private set; }

    public Guid? ReturnId { get; private set; }

    public PaymentMethod Method { get; private set; }

    public Money Amount { get; private set; } = null!;

    public PaymentStatus Status { get; private set; }

    public TefReference? Tef { get; private set; }

    public int Installments { get; private set; } = 1;

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? RefundedAt { get; private set; }

    /// <summary>Who in the back office concluded a refund the counter left owed.</summary>
    public string? ResolvedBy { get; private set; }

    /// <summary>How it was concluded, in the back office's words (acquirer portal, Pix, cash...).</summary>
    public string? Resolution { get; private set; }

    private PaymentTransaction(PaymentTransactionId id) : base(id)
    {
    }

    // EF Core
    private PaymentTransaction()
    {
    }

    public static bool RequiresTef(PaymentMethod method) =>
        method is PaymentMethod.Credit or PaymentMethod.Debit or PaymentMethod.Voucher;

    /// <summary>A capture already approved at the till (cash, Pix or an authorized TEF).</summary>
    public static Result<PaymentTransaction> ApprovedForSale(
        TenantId tenant, BusinessDate businessDate, Guid saleId, PaymentMethod method, Money amount,
        TefReference? tef, DateTimeOffset at, int installments = 1)
    {
        ArgumentNullException.ThrowIfNull(amount);
        if (amount.Amount <= 0m) return Result.Failure<PaymentTransaction>(PaymentErrors.NonPositiveAmount);
        if (RequiresTef(method) && tef is null) return Result.Failure<PaymentTransaction>(PaymentErrors.TefRequired);
        if (installments < 1) return Result.Failure<PaymentTransaction>(PaymentErrors.InvalidInstallments);

        return new PaymentTransaction(PaymentTransactionId.New())
        {
            Tenant = tenant,
            BusinessDate = businessDate,
            SaleId = saleId,
            Method = method,
            Amount = amount,
            Status = PaymentStatus.Approved,
            Tef = tef,
            Installments = installments,
            CreatedAt = at,
        };
    }

    /// <summary>
    /// Money going back to the customer for a return (ADR-0017), as its own transaction:
    /// the sale's payment stays approved - a partial return does not undo the sale. When
    /// the acquirer (or the PSP, for Pix) did not confirm, it is recorded as refund_failed:
    /// "awaiting refund", visible to operations, never silently dropped.
    /// </summary>
    public static Result<PaymentTransaction> RefundForReturn(
        TenantId tenant, BusinessDate businessDate, Guid returnId, PaymentMethod method, Money amount,
        TefReference? refundTef, bool confirmed, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(amount);
        if (amount.Amount <= 0m) return Result.Failure<PaymentTransaction>(PaymentErrors.NonPositiveAmount);
        if (confirmed && RequiresTef(method) && refundTef is null) return Result.Failure<PaymentTransaction>(PaymentErrors.TefRequired);

        return new PaymentTransaction(PaymentTransactionId.New())
        {
            Tenant = tenant,
            BusinessDate = businessDate,
            ReturnId = returnId,
            Method = method,
            Amount = amount,
            Status = confirmed ? PaymentStatus.Refunded : PaymentStatus.RefundFailed,
            Tef = confirmed ? refundTef : null,
            CreatedAt = at,
            RefundedAt = confirmed ? at : null,
        };
    }

    /// <summary>Compensation (ADR-0016). Idempotent: refunding twice is the same refund.</summary>
    public Result Refund(DateTimeOffset at)
    {
        if (Status == PaymentStatus.Refunded) return Result.Success();
        if (Status != PaymentStatus.Approved) return Result.Failure(PaymentErrors.NotRefundable(Status));

        Status = PaymentStatus.Refunded;
        RefundedAt = at;
        return Result.Success();
    }

    /// <summary>
    /// The back office concludes a refund the acquirer did not confirm at the counter
    /// (Fase 9): done in the acquirer's portal, or by another means the customer agreed
    /// to. Who and how stay on the transaction; the refund's own TEF reference when there is one.
    /// </summary>
    public Result ConcludeOwedRefund(TefReference? refundTef, string resolvedBy, string resolution, DateTimeOffset at)
    {
        if (Status != PaymentStatus.RefundFailed || ReturnId is null) return Result.Failure(PaymentErrors.NotOwed(Status));
        if (string.IsNullOrWhiteSpace(resolvedBy) || string.IsNullOrWhiteSpace(resolution)) return Result.Failure(PaymentErrors.ResolutionRequired);

        Status = PaymentStatus.Refunded;
        Tef = refundTef;
        RefundedAt = at;
        ResolvedBy = resolvedBy.Trim();
        Resolution = resolution.Trim();
        return Result.Success();
    }

    public Result MarkRefundFailed()
    {
        if (Status != PaymentStatus.Approved) return Result.Failure(PaymentErrors.NotRefundable(Status));

        Status = PaymentStatus.RefundFailed;
        return Result.Success();
    }
}

public static class PaymentErrors
{
    public static readonly Error NonPositiveAmount = Error.Validation("payments.non_positive_amount", "A payment must be greater than zero.");

    public static readonly Error TefRequired = Error.Validation(
        "payments.tef_required", "Card and voucher payments need the TEF reference - refunds are issued against it.");

    public static readonly Error InvalidInstallments = Error.Validation("payments.invalid_installments", "Installments start at 1.");

    public static readonly Error ResolutionRequired = Error.Validation(
        "payments.resolution_required", "Say who concluded the refund and how.");

    public static Error NotOwed(PaymentStatus status) => Error.Conflict(
        "payments.not_owed", $"Only a return's refund left unconfirmed can be concluded; this one is {status}.");

    public static Error NotRefundable(PaymentStatus status) => Error.Conflict(
        "payments.not_refundable", $"A {status} payment cannot be refunded.");
}
