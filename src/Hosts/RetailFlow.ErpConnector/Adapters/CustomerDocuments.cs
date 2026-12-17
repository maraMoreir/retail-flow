namespace RetailFlow.ErpConnector.Adapters;

/// <summary>What every adapter does with an ERP's customer document before it leaves the connector.</summary>
internal static class CustomerDocuments
{
    /// <summary>
    /// The CPF as 11 digits, check digits verified; null for a CNPJ, a blank or a typo. A
    /// malformed document would never match a till's lookup, and the replica keeps only what
    /// a store can identify a person by (ADR-0027).
    /// </summary>
    public static string? Cpf(string? raw)
    {
        if (raw is null) return null;
        var digits = new string(raw.Where(char.IsAsciiDigit).ToArray());
        if (digits.Length != 11 || digits.All(d => d == digits[0])) return null;

        static int Check(string d, int length)
        {
            var sum = 0;
            for (var i = 0; i < length; i++) sum += (d[i] - '0') * (length + 1 - i);
            var rest = sum * 10 % 11;
            return rest == 10 ? 0 : rest;
        }

        return Check(digits, 9) == digits[9] - '0' && Check(digits, 10) == digits[10] - '0' ? digits : null;
    }
}
