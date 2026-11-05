namespace RetailFlow.Sales;

/// <summary>
/// Technical identity, used for idempotency and for referencing a sale from other
/// modules. The business identity is <see cref="RetailFlow.SharedKernel.Identity.TransactionKey"/>.
/// </summary>
public readonly record struct SaleId(Guid Value)
{
    public static SaleId New() => new(Guid.CreateVersion7());

    public static SaleId From(Guid value) => value == Guid.Empty
        ? throw new ArgumentException("SaleId cannot be empty.", nameof(value))
        : new SaleId(value);

    public override string ToString() => Value.ToString();
}

public enum SaleStatus
{
    Open,
    Completed,
    Cancelled,
}
