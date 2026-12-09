using System.Security.Cryptography;
using System.Text;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Customers;

/// <summary>
/// A CPF as the cloud keeps it: an HMAC-SHA256 under a key the database never sees.
/// Looking a customer up is an equality test, and a keyed hash answers that without the
/// replica holding a single document - a dump of the table is names and opaque strings.
///
/// Keyed, not salted-and-stored, because the CPF space is about 10^9: a plain or salted
/// SHA-256 is reversed by brute force in minutes (ADR-0027). Rotating the key means
/// re-fingerprinting from the source, which is what the ERP's full snapshot is for.
/// </summary>
public sealed class DocumentFingerprint
{
    private readonly byte[] _key;

    public DocumentFingerprint(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length < 32) throw new ArgumentException("The fingerprint key must have at least 256 bits.", nameof(key));
        _key = key;
    }

    public static DocumentFingerprint FromSecret(string secret) =>
        new(Encoding.UTF8.GetBytes(string.IsNullOrWhiteSpace(secret) ? throw new ArgumentException("The fingerprint key is missing.", nameof(secret)) : secret));

    /// <summary>The fingerprint of a CPF, or null when it is not one - punctuation is ignored, check digits are not.</summary>
    public string? Of(string? document)
    {
        var digits = new string((document ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        if (!Cpf.IsValid(digits)) return null;
        return Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(digits)));
    }
}
