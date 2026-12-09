using RetailFlow.SharedKernel.Results;

namespace RetailFlow.Sales;

public static class SalesErrors
{
    public static Error NotOpen(SaleStatus status) => Error.Conflict(
        "sales.not_open", $"The sale is {status}; only an open sale can change.");

    public static readonly Error AlreadyCompleted = Error.Conflict(
        "sales.already_completed",
        "A completed sale is not cancelled here: once the fiscal document exists, it is a fiscal cancellation or a return (ADR-0017).");

    public static Error LineNotFound(int number) => Error.NotFound("sales.line_not_found", $"Line {number} does not exist.");

    public static Error LineAlreadyCancelled(int number) => Error.Conflict("sales.line_already_cancelled", $"Line {number} is already cancelled.");

    public static readonly Error InvalidSequence = Error.Validation("sales.invalid_sequence", "The register sequence must be positive.");

    public static readonly Error ReasonRequired = Error.Validation("sales.reason_required", "Cancelling needs a reason.");

    public static readonly Error CurrencyMismatch = Error.Validation("sales.currency_mismatch", "The amount is not in the sale's currency.");

    public static readonly Error DiscountExceedsLine = Error.Validation("sales.discount_exceeds_line", "A line discount cannot exceed the line value.");

    public static readonly Error DiscountExceedsSale = Error.Validation("sales.discount_exceeds_sale", "The sale discount cannot exceed what the lines are worth after their own discounts.");

    public static readonly Error NoLines = Error.Validation("sales.no_lines", "A sale needs at least one line that is not cancelled.");

    public static readonly Error NothingToCharge = Error.Validation("sales.nothing_to_charge", "The sale total must be greater than zero.");

    public static readonly Error ZeroPayment = Error.Validation("sales.zero_payment", "A payment must be greater than zero.");

    public static Error TefRequired(string method) => Error.Validation(
        "sales.tef_required", $"A {method} payment needs its TEF reference - refunds are issued against it.");

    public static Error Underpaid(decimal missing) => Error.Validation("sales.underpaid", $"Payments are {missing:F2} short of the total.");

    public static readonly Error ChangeOnlyFromCash = Error.Validation(
        "sales.change_only_from_cash", "Card, Pix and voucher payments cannot exceed the total: change is only given in cash.");
}
