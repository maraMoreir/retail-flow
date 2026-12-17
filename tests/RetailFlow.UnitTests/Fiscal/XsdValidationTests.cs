using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Nfe;
using RetailFlow.Fiscal.Signing;

namespace RetailFlow.UnitTests.Fiscal;

/// <summary>
/// The XML the RetailFlow builds, against the official schemas of the layout in force
/// (Fiscal/Schemas, PL 010i with the IBS/CBS group of NT 2025.002). A field the layout came
/// to require, or one in the wrong place, fails here in CI instead of at SEFAZ as a
/// rejection in the middle of a sale.
/// </summary>
public sealed class XsdValidationTests
{
    private static readonly string SchemaRoot = Path.Combine(AppContext.BaseDirectory, "Fiscal", "Schemas");

    private static readonly Lazy<XmlSchemaSet> Nfe = new(() => Load(Path.Combine(SchemaRoot, "PL_010i_v1.02", "nfe_v4.00.xsd")));
    private static readonly Lazy<XmlSchemaSet> Cancellation = new(() => Load(Path.Combine(SchemaRoot, "Evento_Canc_PL_v1.01", "eventoCancNFe_v1.00.xsd")));

    private static readonly Emitter Emitter = new(
        "12345678000195", "LOJA DEMO LTDA", "123456789110", 3,
        new Address("Rua A", "100", "Centro", 3550308, "Sao Paulo", "SP", "01001000"), StateCode: 35);

    [Theory]
    [InlineData(EmissionMode.Normal)]
    [InlineData(EmissionMode.OfflineContingency)]
    public void TheNfce_IsValidAgainstTheOfficialSchema(EmissionMode mode)
    {
        using var a1 = TestA1();
        var signed = NfeSigner.Sign(NfceXmlBuilder.Build(NfceDocumentTests.Document(mode)), a1).Document;

        AssertValid(signed, Nfe.Value);
        Assert.NotEmpty(signed.Descendants(NfceXmlBuilder.Ns + "IBSCBS")); // the reform group is there, not just tolerated as absent
    }

    [Fact]
    public void TheReturnNfe_IsValidAgainstTheOfficialSchema()
    {
        using var a1 = TestA1();
        var (doc, _) = ReturnNfeBuilder.Build(new ReturnNfeRequest(
            Emitter, Series: 2, Number: 31, RandomCode: 87654321, new DateTimeOffset(2026, 11, 20, 15, 0, 0, TimeSpan.FromHours(-3)),
            NfceDocument.Homologation,
            new ReturnConsumer("12345678909", "MARIA DA SILVA", new Address("Rua B", "20", "Vila Nova", 3550308, "Sao Paulo", "SP", "02002000")),
            NfceXmlBuilder.Build(NfceDocumentTests.Document()), [new ReturnedNfceItem(1, 1m), new ReturnedNfceItem(2, 3m)], "arrependimento"));

        AssertValid(NfeSigner.Sign(doc, a1).Document, Nfe.Value);
    }

    [Fact]
    public void TheCancellationEvent_IsValidAgainstTheOfficialSchema()
    {
        using var a1 = TestA1();
        var key = AccessKey.Parse((string)NfceXmlBuilder.Build(NfceDocumentTests.Document()).Descendants(NfceXmlBuilder.Ns + "infNFe").Single().Attribute("Id")!.Value[3..]);
        var evento = FiscalEventsXml.Cancellation(key, "135260000001234", "Venda registrada em duplicidade no caixa",
            new DateTimeOffset(2026, 11, 15, 10, 45, 0, TimeSpan.FromHours(-3)), NfceDocument.Homologation);

        AssertValid(NfeSigner.Sign(evento, a1, "infEvento").Document, Cancellation.Value);
    }

    [Fact]
    public void AFieldOutOfPlace_IsCaught()
    {
        // The net works: an NFC-e missing a required group is refused by the same validation.
        using var a1 = TestA1();
        var xml = NfceXmlBuilder.Build(NfceDocumentTests.Document());
        xml.Descendants(NfceXmlBuilder.Ns + "ide").Single().Element(NfceXmlBuilder.Ns + "mod")!.Remove(); // the model, always required

        Assert.NotEmpty(Validate(NfeSigner.Sign(xml, a1).Document, Nfe.Value));
    }

    // Every error spelled out: a failure here should say which field the layout wants.
    private static void AssertValid(XDocument document, XmlSchemaSet schemas)
    {
        var errors = Validate(document, schemas);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
    }

    private static List<string> Validate(XDocument document, XmlSchemaSet schemas)
    {
        var errors = new List<string>();
        // Round-trip through text: what SEFAZ receives is the serialised document.
        var parsed = XDocument.Parse(document.ToString(SaveOptions.DisableFormatting));
        parsed.Validate(schemas, (_, e) => errors.Add($"{e.Severity}: {e.Message}"));
        return errors;
    }

    private static XmlSchemaSet Load(string path)
    {
        var set = new XmlSchemaSet { XmlResolver = new XmlUrlResolver() }; // the packages include their sibling files
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Parse, XmlResolver = new XmlUrlResolver() });
        set.Add(null, reader);
        set.Compile();
        return set;
    }

    private static X509Certificate2 TestA1()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=LOJA DEMO LTDA:12345678000195", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }
}
