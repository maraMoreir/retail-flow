using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RetailFlow.SharedKernel.Identity;

/// <summary>
/// The till PIN (ADR-0038): set in the back office, checked at the store without internet.
/// Only its PBKDF2-SHA256 hash is stored, as <c>pbkdf2-sha256$iterations$salt$hash</c>, so the
/// cloud hashes and the Store Edge verifies with the same code.
/// </summary>
public static class OperatorPin
{
    private const string Scheme = "pbkdf2-sha256";
    private const int Iterations = 120_000;
    private const int SaltBytes = 16;
    private const int HashBytes = 32;

    /// <summary>4 to 8 digits, not all the same and not a straight run (1234, 4321).</summary>
    public static bool IsAcceptable(string? pin)
    {
        if (pin is null || pin.Length is < 4 or > 8 || !pin.All(char.IsAsciiDigit)) return false;
        if (pin.All(c => c == pin[0])) return false;

        var steps = Enumerable.Range(1, pin.Length - 1).Select(i => pin[i] - pin[i - 1]).Distinct().ToList();
        return !(steps.Count == 1 && Math.Abs(steps[0]) == 1);
    }

    public static string Hash(string pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
        return string.Join('$', Scheme, Iterations.ToString(CultureInfo.InvariantCulture), Convert.ToBase64String(salt), Convert.ToBase64String(hash));
    }

    public static bool Verify(string? pin, string? stored)
    {
        if (string.IsNullOrEmpty(pin) || string.IsNullOrEmpty(stored)) return false;
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != Scheme || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations)) return false;

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
