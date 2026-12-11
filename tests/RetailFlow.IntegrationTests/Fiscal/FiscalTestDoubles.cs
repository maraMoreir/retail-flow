extern alias fiscalhost;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using RetailFlow.Contracts.Returns;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.Fiscal.Signing;
using RetailFlow.Fiscal.Taxation;
using fiscalhost::RetailFlow.Fiscal.Host;

namespace RetailFlow.IntegrationTests.Fiscal;

/// <summary>The store the fiscal tests sell and return in, and the documents it issues.</summary>
public static class FiscalSamples
{
    public const string Cnpj = "12345678000195";

    public static readonly DateTimeOffset SoldAt = new(2026, 11, 15, 10, 30, 0, TimeSpan.FromHours(-3));

    /// <summary>The store's authorised NFC-e: coffee 2 × 9.90, CFOP 5102, ICMS 18%, signed with its A1.</summary>
    public static (AccessKey Key, string Xml) SignedNfce(X509Certificate2 a1, long number)
    {
        var store = new StoreTaxProfile("SP", TaxRegime.Normal, PisCofinsRegime.NonCumulative);
        var coffee = new TaxClassification("09012100", null, 0, "5102", IcmsTreatment.Taxed, 18m);
        var document = new NfceDocument(
            new Emitter(Cnpj, "LOJA DEMO LTDA", "123456789110", 3, new Address("Rua A", "100", "Centro", 3550308, "Sao Paulo", "SP", "01001000"), StateCode: 35),
            Series: 1, number, RandomCode: 12345678, SoldAt, EmissionMode.Normal, NfceDocument.Homologation,
            [new NfceItem("C", null, "CAFE 500G", "UN", 2, 9.90m, 19.80m, 0m, coffee,
                TaxEngine.ComputeItem(new TaxableItem(1, "C", 19.80m, coffee), store, IbsCbsRates.TestYear2026))],
            [new NfcePayment(PaymentCode.Cash, 20m)], Change: 0.20m);
        return (document.Key, NfeSigner.Sign(NfceXmlBuilder.Build(document), a1).Document.ToString(SaveOptions.DisableFormatting));
    }

    /// <summary>One coffee of the sale's line 1 brought back, with the consumer the NF-e names.</summary>
    public static ReturnCompletedV1 Returned(Guid tenant, Guid saleId, Guid? returnId = null) => new(
        Guid.CreateVersion7(), tenant, returnId ?? Guid.CreateVersion7(), Guid.CreateVersion7(), new DateOnly(2026, 11, 20),
        saleId, "store/2026-11-15/001/1", null, "BRL", 9.90m, DateTimeOffset.UtcNow,
        [new ReturnCompletedV1.Item(1, "C", 1m, "regret", false, 9.90m)],
        [new ReturnCompletedV1.Refund("cash", 9.90m, "refunded")],
        new ReturnCompletedV1.ConsumerData("12345678909", "MARIA DA SILVA", "Rua B", "20", "Vila Nova", 3550308, "Sao Paulo", "SP", "02002000"));
}

/// <summary>One throwaway A1 for the store, as the vault would hand it over.</summary>
public sealed class TestVault : ICertificateVault, IDisposable
{
    public TestVault()
    {
        using var rsa = RSA.Create(2048);
        using var created = new CertificateRequest("CN=LOJA DEMO LTDA:" + FiscalSamples.Cnpj, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        A1 = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null); // owns its key, independent of rsa
    }

    public X509Certificate2 A1 { get; }

    public X509Certificate2? For(string cnpj) => cnpj == FiscalSamples.Cnpj ? A1 : null;

    public void Dispose() => A1.Dispose();
}

/// <summary>SEFAZ answering from a script (authorising when the script is empty); it counts what it was asked.</summary>
public sealed class ScriptedSefaz : ISefazClients, ISefazClient
{
    public static readonly SefazAnswer Authorized = new(true, SefazStatus.Authorized, "Autorizado o uso da NF-e", "135260000099999", RawXml:
        "<retEnviNFe xmlns=\"http://www.portalfiscal.inf.br/nfe\" versao=\"4.00\"><cStat>104</cStat>" +
        "<protNFe versao=\"4.00\"><infProt><cStat>100</cStat><nProt>135260000099999</nProt></infProt></protNFe></retEnviNFe>");

    private int _authorizations;
    private int _consultations;

    public System.Collections.Concurrent.ConcurrentQueue<SefazAnswer> Authorize { get; } = new();

    public SefazAnswer ConsultAnswer { get; set; } = new(true, SefazStatus.NotFound, "NF-e nao consta na base de dados da SEFAZ");

    public int Authorizations => _authorizations;

    public int Consultations => _consultations;

    public System.Collections.Concurrent.ConcurrentQueue<string> Events { get; } = new();

    public System.Collections.Concurrent.ConcurrentQueue<string> Inutilizations { get; } = new();

    public int? LastModel { get; private set; }

    public SefazAnswer EventAnswer { get; set; } = new(true, SefazStatus.EventRegistered, "Evento registrado e vinculado a NF-e", "135260000077777", RawXml:
        "<retEnvEvento xmlns=\"http://www.portalfiscal.inf.br/nfe\" versao=\"1.00\"><cStat>128</cStat>" +
        "<retEvento versao=\"1.00\"><infEvento><cStat>135</cStat><nProt>135260000077777</nProt></infEvento></retEvento></retEnvEvento>");

    public SefazAnswer InutilizeAnswer { get; set; } = new(true, SefazStatus.Inutilized, "Inutilizacao de numero homologado", "135260000088888", RawXml:
        "<retInutNFe xmlns=\"http://www.portalfiscal.inf.br/nfe\" versao=\"4.00\"><infInut><cStat>102</cStat><nProt>135260000088888</nProt></infInut></retInutNFe>");

    public ISefazClient For(int stateCode, X509Certificate2 a1, int model)
    {
        LastModel = model;
        return this;
    }

    public Task<SefazAnswer> AuthorizeAsync(string signedNfeXml, long batchId, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _authorizations);
        return Task.FromResult(Authorize.TryDequeue(out var answer) ? answer : Authorized);
    }

    public Task<SefazAnswer> ConsultAsync(AccessKey key, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _consultations);
        return Task.FromResult(ConsultAnswer);
    }

    public Task<SefazAnswer> StatusAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<SefazAnswer> SendEventAsync(string signedEventXml, long batchId, CancellationToken cancellationToken = default)
    {
        Events.Enqueue(signedEventXml);
        return Task.FromResult(EventAnswer);
    }

    public Task<SefazAnswer> InutilizeAsync(string signedInutilizationXml, CancellationToken cancellationToken = default)
    {
        Inutilizations.Enqueue(signedInutilizationXml);
        return Task.FromResult(InutilizeAnswer);
    }
}
