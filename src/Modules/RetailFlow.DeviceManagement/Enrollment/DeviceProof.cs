using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RetailFlow.DeviceManagement.Enrollment;

/// <summary>
/// Proof of possession of the device's private key (ADR-0026). The Edge signs
/// "deviceId|timestamp|nonce" with the ECDSA P-256 key it generated itself; the cloud
/// verifies with the public key it stored at enrollment. No shared secret exists, so
/// none can leak - and a captured proof is useless after its short window or a second use.
/// </summary>
public static class DeviceProof
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    public static string Payload(Guid deviceId, DateTimeOffset at, string nonce) =>
        string.Create(CultureInfo.InvariantCulture, $"{deviceId:D}|{at.ToUnixTimeSeconds()}|{nonce}");

    /// <summary>The Edge side: sign with the private key that never leaves the machine.</summary>
    public static string Sign(ECDsa privateKey, Guid deviceId, DateTimeOffset at, string nonce)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        return Convert.ToBase64String(privateKey.SignData(Encoding.UTF8.GetBytes(Payload(deviceId, at, nonce)), HashAlgorithmName.SHA256));
    }

    /// <summary>The cloud side: the public key from enrollment, a fresh timestamp, a valid signature.</summary>
    public static bool Verify(string publicKeySpkiBase64, Guid deviceId, DateTimeOffset at, string nonce, string signatureBase64, DateTimeOffset now)
    {
        if ((now - at).Duration() > Window) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeySpkiBase64), out _);
            return key.VerifyData(Encoding.UTF8.GetBytes(Payload(deviceId, at, nonce)), Convert.FromBase64String(signatureBase64), HashAlgorithmName.SHA256);
        }
        catch (FormatException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>A new device key: P-256, generated where it will live.</summary>
    public static ECDsa NewKey() => ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public static string PublicKeyOf(ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
    }
}
