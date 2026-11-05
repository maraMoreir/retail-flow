using RetailFlow.Payments;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Sales;

/// <summary>
/// A tender taken at the till. Card and voucher payments carry the TEF reference, because
/// a refund is issued against the concentrator's transaction id - without it the sale saga
/// would have nothing to compensate with.
/// </summary>
public sealed record SalePayment(PaymentMethod Method, Money Amount, TefReference? Tef)
{
    internal static bool RequiresTef(PaymentMethod method) =>
        method is PaymentMethod.Credit or PaymentMethod.Debit or PaymentMethod.Voucher;
}
