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
/// </summary>
internal sealed class DevelopmentCertificate(FiscalSettings settings) : ICertificateSource, IDisposable
{
    private readonly Lazy<X509Certificate2> _certificate = new(() =>
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN=DESENVOLVIMENTO SEM VALOR FISCAL:{settings.Cnpj}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
    });

    public X509Certificate2 Certificate() => _certificate.Value;

    public void Dispose()
    {
        if (_certificate.IsValueCreated) _certificate.Value.Dispose();
    }
}
