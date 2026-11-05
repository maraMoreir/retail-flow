using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Cashier;

public enum CashMovementKind
{
    /// <summary>Sangria: cash taken from the drawer to the safe.</summary>
    Withdrawal,

    /// <summary>Suprimento: change put into the drawer.</summary>
    Supply,
}

/// <summary>
/// A cash movement that is not a sale. Reason and authoriser are mandatory: a withdrawal
/// nobody can account for is exactly the loss the cash session exists to detect.
/// </summary>
public sealed record CashMovement(
    CashMovementKind Kind,
    Money Amount,
    string Reason,
    Guid AuthorizedBy,
    DateTimeOffset OccurredAt)
{
    // EF Core: it cannot bind an owned Money through the constructor.
    private CashMovement() : this(default, null!, null!, default, default)
    {
    }
}
