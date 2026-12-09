using System.Security.Cryptography;
using System.Text;

namespace RetailFlow.DeviceManagement.Fleet;

/// <summary>
/// The update package's signature (ADR-0025): the publisher signs "version|sha256" with its
/// release key; the Edge verifies with the public half pinned in its configuration before
/// it does anything else - a package from anywhere else, or altered on the way, is never
/// installed, however it arrived.
/// </summary>
public static class ReleaseSignature
{
    public static string Payload(string version, string sha256) => $"{version}|{sha256.ToLowerInvariant()}";

    public static string Sign(ECDsa publisherKey, string version, string sha256)
    {
        ArgumentNullException.ThrowIfNull(publisherKey);
        return Convert.ToBase64String(publisherKey.SignData(Encoding.UTF8.GetBytes(Payload(version, sha256)), HashAlgorithmName.SHA256));
    }

    public static bool Verify(string publisherPublicKeySpki, Release release)
    {
        ArgumentNullException.ThrowIfNull(release);
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publisherPublicKeySpki), out _);
            return key.VerifyData(Encoding.UTF8.GetBytes(Payload(release.Version, release.Sha256)), Convert.FromBase64String(release.Signature), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Checksum of the bytes actually downloaded - the signature covers the expected one.</summary>
    public static string Sha256Of(Stream package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return Convert.ToHexString(SHA256.HashData(package)).ToLowerInvariant();
    }
}
