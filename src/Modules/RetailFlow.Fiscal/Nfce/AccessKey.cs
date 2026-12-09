using System.Globalization;

namespace RetailFlow.Fiscal.Nfce;

/// <summary>Emission type (tpEmis) as it goes into the access key and the XML.</summary>
public enum EmissionMode
{
    Normal = 1,

    /// <summary>NFC-e offline contingency: signed and printed now, transmitted when SEFAZ is back.</summary>
    OfflineContingency = 9,
}

/// <summary>
/// The 44-digit chave de acesso: cUF(2) AAMM(4) CNPJ(14) mod(2) série(3) nNF(9) tpEmis(1)
/// cNF(8) cDV(1). It identifies the document before SEFAZ ever sees it, which is what
/// makes "consult the key before re-issuing" possible after a timeout (ADR-0006).
///
/// The check digit is módulo 11 with weights 2 to 9 from the right; a remainder of 0 or 1
/// gives 0.
/// </summary>
public readonly record struct AccessKey
{
    public string Value { get; }

    private AccessKey(string value) => Value = value;

    public static AccessKey Compose(
        int stateCode, DateTimeOffset issuedAt, string cnpj, int model, int series, long number, EmissionMode mode, int randomCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cnpj);
        if (cnpj.Length != 14 || !cnpj.All(char.IsAsciiDigit)) throw new ArgumentException("CNPJ must have 14 digits.", nameof(cnpj));
        if (stateCode is < 11 or > 53) throw new ArgumentOutOfRangeException(nameof(stateCode), stateCode, "Not an IBGE state code.");
        if (series is < 0 or > 999) throw new ArgumentOutOfRangeException(nameof(series), series, "Series has three digits.");
        if (number is < 1 or > 999_999_999) throw new ArgumentOutOfRangeException(nameof(number), number, "nNF has nine digits.");
        if (randomCode is < 0 or > 99_999_999) throw new ArgumentOutOfRangeException(nameof(randomCode), randomCode, "cNF has eight digits.");

        var body = string.Create(CultureInfo.InvariantCulture,
            $"{stateCode:00}{issuedAt:yyMM}{cnpj}{model:00}{series:000}{number:000000000}{(int)mode}{randomCode:00000000}");
        return new AccessKey(body + CheckDigit(body));
    }

    public static AccessKey Parse(string value)
    {
        if (value is null || value.Length != 44 || !value.All(char.IsAsciiDigit))
        {
            throw new FormatException("An access key has 44 digits.");
        }

        if (CheckDigit(value[..43]) != value[43] - '0') throw new FormatException("Access key check digit does not match.");
        return new AccessKey(value);
    }

    public int StateCode => int.Parse(Value.AsSpan(0, 2), CultureInfo.InvariantCulture);

    public string Cnpj => Value.Substring(6, 14);

    public int Model => int.Parse(Value.AsSpan(20, 2), CultureInfo.InvariantCulture);

    public int Series => int.Parse(Value.AsSpan(22, 3), CultureInfo.InvariantCulture);

    public long Number => long.Parse(Value.AsSpan(25, 9), CultureInfo.InvariantCulture);

    public EmissionMode Mode => (EmissionMode)(Value[34] - '0');

    public int RandomCode => int.Parse(Value.AsSpan(35, 8), CultureInfo.InvariantCulture);

    public int Digit => Value[43] - '0';

    public static int CheckDigit(string digits)
    {
        ArgumentNullException.ThrowIfNull(digits);
        var sum = 0;
        var weight = 2;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            sum += (digits[i] - '0') * weight;
            weight = weight == 9 ? 2 : weight + 1;
        }

        var remainder = sum % 11;
        return remainder < 2 ? 0 : 11 - remainder;
    }

    public override string ToString() => Value;
}
