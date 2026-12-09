namespace RetailFlow.SharedKernel.Identity;

/// <summary>
/// The CPF check: eleven digits whose last two are the modulo-11 check digits of the rest.
/// Personal data (ADR-0027): this type validates, it never formats a CPF for a log.
/// </summary>
public static class Cpf
{
    public static bool IsValid(string? value)
    {
        if (value is not { Length: 11 } || !value.All(char.IsAsciiDigit)) return false;
        if (value.All(c => c == value[0])) return false; // 000.000.000-00 and friends pass the arithmetic and are not CPFs

        return Digit(value, 9) == value[9] - '0' && Digit(value, 10) == value[10] - '0';

        static int Digit(string digits, int length)
        {
            var sum = 0;
            for (var i = 0; i < length; i++) sum += (digits[i] - '0') * (length + 1 - i);
            var remainder = sum % 11;
            return remainder < 2 ? 0 : 11 - remainder;
        }
    }
}
