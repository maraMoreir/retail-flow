namespace RetailFlow.SharedKernel.ValueObjects;

/// <summary>
/// Price per unit, with up to ten decimal places - the precision NF-e/NFC-e accept for
/// <c>vUnCom</c>.
///
/// Deliberately not <see cref="Money"/>, which rounds to two places on construction.
/// Retail prices per kilogram, per litre or per unit of a bulk pack routinely carry more
/// precision than cents; rounding the unit price first and multiplying afterwards turns a
/// R$ 49.999/kg cut into R$ 50.00/kg before any arithmetic happens. The line total is
/// rounded once, at the end, by <see cref="Total"/>.
/// </summary>
public readonly record struct UnitPrice
{
    public const int MaxDecimals = 10;

    public decimal Value { get; }

    public Currency Currency { get; }

    private UnitPrice(decimal value, Currency currency)
    {
        Value = value;
        Currency = currency;
    }

    public static UnitPrice Of(decimal value, Currency currency)
    {
        if (value < 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "A unit price cannot be negative.");
        }

        if (decimal.Round(value, MaxDecimals) != value)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, $"A unit price accepts at most {MaxDecimals} decimal places.");
        }

        return new UnitPrice(value, currency);
    }

    /// <summary>
    /// Quantity times price, rounded once to cents - half to even, which is the ABNT NBR
    /// 5891 rule and the same <see cref="Money"/> applies.
    /// </summary>
    public Money Total(Quantity quantity) => new(quantity.Value * Value, Currency);

    public override string ToString() => $"{Value.ToString("0.##########", System.Globalization.CultureInfo.InvariantCulture)} {Currency}";
}
