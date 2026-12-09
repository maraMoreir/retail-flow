namespace RetailFlow.SharedKernel.ValueObjects;

/// <summary>
/// How much of a product: units, or kilograms off the scale. Positive, with at most four
/// decimal places - the precision NF-e/NFC-e accept for <c>qCom</c>. An <c>int</c> cannot
/// sell 0.385 kg of meat, and more than four places would be rejected by SEFAZ, so both
/// limits are enforced here rather than discovered at authorisation time.
/// </summary>
public readonly record struct Quantity : IComparable<Quantity>
{
    public const int MaxDecimals = 4;

    public decimal Value { get; }

    private Quantity(decimal value) => Value = value;

    public static Quantity Of(decimal value)
    {
        if (value <= 0m)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, "Quantity must be positive.");
        }

        if (decimal.Round(value, MaxDecimals) != value)
        {
            throw new ArgumentOutOfRangeException(nameof(value), value, $"Quantity accepts at most {MaxDecimals} decimal places.");
        }

        return new Quantity(value);
    }

    public int CompareTo(Quantity other) => Value.CompareTo(other.Value);

    public static bool operator <(Quantity left, Quantity right) => left.CompareTo(right) < 0;

    public static bool operator <=(Quantity left, Quantity right) => left.CompareTo(right) <= 0;

    public static bool operator >(Quantity left, Quantity right) => left.CompareTo(right) > 0;

    public static bool operator >=(Quantity left, Quantity right) => left.CompareTo(right) >= 0;

    public override string ToString() => Value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
}
