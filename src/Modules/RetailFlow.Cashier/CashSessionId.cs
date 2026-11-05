namespace RetailFlow.Cashier;

public readonly record struct CashSessionId(Guid Value)
{
    public static CashSessionId New() => new(Guid.CreateVersion7());

    public static CashSessionId From(Guid value) => value == Guid.Empty
        ? throw new ArgumentException("CashSessionId cannot be empty.", nameof(value))
        : new CashSessionId(value);

    public override string ToString() => Value.ToString();
}
