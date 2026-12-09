using RetailFlow.SharedKernel.Payments;

namespace RetailFlow.Cashier;

/// <summary>
/// One line of a blind cash count: what the operator declared for one payment method,
/// against what the system expected.
///
/// Blind, because the operator declares before seeing the expected figure - shown first,
/// they type it back, and the count becomes theatre that always balances. Per method,
/// because differences that cancel out in the total (cash up, card down) are the classic
/// pattern of diversion. And the difference is always recorded, never absorbed: a
/// difference rounded to zero destroys the only signal that detects systematic loss.
///
/// See docs/ADRs/ADR-0018-sessao-de-caixa.md.
/// </summary>
public sealed record ClosingCount(PaymentMethod Method, decimal Declared, decimal Expected)
{
    public decimal Difference => Declared - Expected;

    public bool Balances => Difference == 0m;

    /// <summary>Whether this difference needs a manager's justification to close the session.</summary>
    public bool RequiresJustification(decimal tolerance) => Math.Abs(Difference) > tolerance;
}
