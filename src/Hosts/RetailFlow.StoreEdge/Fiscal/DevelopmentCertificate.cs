using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace RetailFlow.StoreEdge.Fiscal;

/// <summary>
/// A throwaway self-signed certificate for a developer's machine, used only in the
/// Development environment and only when no A1 thumbprint is configured. It lets the till
/// be exercised end to end before the taxpayer's A1 exists (CRONOGRAMA, phase 15).
///
/// SEFAZ does not trust it - it is not even offered in the TLS handshake - so every NFC-e
/// signed with it goes to offline contingency (tpEmis=9) and waits for a transmission that
/// will not succeed. That is the honest picture of a store without its certificate.
///
/// Like the OS store, it hands out a new instance on every call: callers dispose what they
/// get, so a shared instance would be dead after the first NFC-e.
/// </summary>
internal sealed class DevelopmentCertificate(FiscalSettings settings) : ICertificateSource
{
    private readonly Lazy<byte[]> _pkcs12 = new(() =>
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN=DESENVOLVIMENTO SEM VALOR FISCAL:{settings.Cnpj}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return created.Export(X509ContentType.Pkcs12);
    });

    public X509Certificate2 Certificate() => X509CertificateLoader.LoadPkcs12(_pkcs12.Value, null);
}
