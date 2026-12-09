using RetailFlow.SharedKernel.Results;

namespace RetailFlow.Cashier;

public static class CashierErrors
{
    public static Error NotOpen(CashSessionStatus status) => Error.Conflict(
        "cashier.session_not_open", $"The cash session is {status}; sales and cash movements need an open session.");

    public static Error NotClosing(CashSessionStatus status) => Error.Conflict(
        "cashier.session_not_closing", $"The cash session is {status}; begin closing before counting.");

    public static Error NotClosed(CashSessionStatus status) => Error.Conflict(
        "cashier.session_not_closed", $"The cash session is {status}; only a closed session can be reconciled.");

    public static readonly Error AlreadyCounted = Error.Conflict(
        "cashier.already_counted",
        "The count was already declared. It is blind: once the expected figures are revealed it cannot be redone.");

    public static readonly Error NotCounted = Error.Conflict(
        "cashier.not_counted", "Declare the count before closing the session.");

    public static Error MissingMethods(IEnumerable<string> methods) => Error.Validation(
        "cashier.count_incomplete", "Every payment method with movement must be counted: " + string.Join(", ", methods) + ".");

    public static readonly Error NegativeDeclaration = Error.Validation(
        "cashier.negative_declaration", "A declared amount cannot be negative.");

    public static readonly Error ReasonRequired = Error.Validation(
        "cashier.reason_required", "Withdrawals and supplies need a reason.");

    public static readonly Error AuthorizerRequired = Error.Validation(
        "cashier.authorizer_required", "Withdrawals and supplies need someone who authorised them.");

    public static readonly Error ZeroAmount = Error.Validation(
        "cashier.zero_amount", "The amount must be greater than zero.");

    public static Error InsufficientCash(decimal available) => Error.Validation(
        "cashier.insufficient_cash", $"The withdrawal exceeds the cash in the drawer ({available:F2}).");

    public static readonly Error CurrencyMismatch = Error.Validation(
        "cashier.currency_mismatch", "The amount is not in the session's currency.");

    public static readonly Error JustificationRequired = Error.Validation(
        "cashier.justification_required",
        "At least one difference exceeds the tolerance; a manager's justification is required to close.");
}
