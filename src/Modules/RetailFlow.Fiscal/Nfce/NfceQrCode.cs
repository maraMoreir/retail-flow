using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RetailFlow.Fiscal.Nfce;

/// <summary>
/// The NFC-e QR Code, version 2 (NT 2016.002, QR Code 2.00). The consumer's phone opens it
/// against the state's portal, so it must be right even when the store is offline.
///
/// Online:  <c>url?p=chave|2|tpAmb|cIdToken|hash</c>
/// Offline: <c>url?p=chave|2|tpAmb|dia|vNF|digVal|cIdToken|hash</c> - offline documents
/// are not at SEFAZ yet, so the code also carries the day, the total and the hex of the
/// signature's DigestValue.
///
/// hash = SHA-1, upper-case hex, of the parameters joined by "|" followed by the CSC (the
/// taxpayer's security code). The CSC is a secret: it comes from configuration, never code.
/// </summary>
public static class NfceQrCode
{
    public const string Version = "2";

    public static string Online(Uri portal, AccessKey key, int environment, int cscId, string csc)
    {
        ArgumentNullException.ThrowIfNull(portal);
        var parameters = string.Join('|', key.Value, Version, environment.ToString(CultureInfo.InvariantCulture), cscId.ToString(CultureInfo.InvariantCulture));
        return $"{portal}?p={parameters}|{Hash(parameters, csc)}";
    }

    public static string Offline(Uri portal, AccessKey key, int environment, DateTimeOffset issuedAt, decimal total, string digestValueBase64, int cscId, string csc)
    {
        ArgumentNullException.ThrowIfNull(portal);
        var digestHex = Convert.ToHexString(Convert.FromBase64String(digestValueBase64)).ToLowerInvariant();
        var parameters = string.Join('|',
            key.Value,
            Version,
            environment.ToString(CultureInfo.InvariantCulture),
            issuedAt.ToString("dd", CultureInfo.InvariantCulture),
            total.ToString("0.00", CultureInfo.InvariantCulture),
            digestHex,
            cscId.ToString(CultureInfo.InvariantCulture));
        return $"{portal}?p={parameters}|{Hash(parameters, csc)}";
    }

    private static string Hash(string parameters, string csc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(csc);
#pragma warning disable CA5350 // SHA-1 is what the NFC-e QR Code specification mandates; it is not our choice.
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(parameters + csc)));
#pragma warning restore CA5350
    }
}
