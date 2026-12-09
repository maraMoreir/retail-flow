using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Signing;
using RetailFlow.Fiscal.Taxation;

namespace RetailFlow.UnitTests.Fiscal;

public class NfceDocumentTests
{
    private static readonly XNamespace Ns = NfceXmlBuilder.Ns;
    private static readonly DateTimeOffset IssuedAt = new(2026, 11, 15, 10, 30, 0, TimeSpan.FromHours(-3));
    private static readonly StoreTaxProfile Store = new("SP", TaxRegime.Normal, PisCofinsRegime.NonCumulative);

    private static readonly Emitter Emitter = new(
        "12345678000195", "LOJA DEMO LTDA", "123456789110", 3,
        new Address("Rua A", "100", "Centro", 3550308, "Sao Paulo", "SP", "01001000"), StateCode: 35);

    internal static NfceDocument Document(EmissionMode mode = EmissionMode.Normal)
    {
        var coffee = new TaxClassification("09012100", null, 0, "5102", IcmsTreatment.Taxed, 18m);
        var beer = new TaxClassification("22030000", "0302100", 0, "5405", IcmsTreatment.StAlreadyWithheld, 0m, PisCofins: PisCofinsTreatment.Monophasic);
        NfceItem Item(int n, string code, TaxClassification c, decimal qty, decimal price, decimal discount) =>
            new(code, null, code == "C" ? "CAFE 500G" : "CERVEJA LATA", "UN", qty, price, decimal.Round(qty * price, 2), discount, c,
                TaxEngine.ComputeItem(new TaxableItem(n, code, decimal.Round(qty * price, 2) - discount, c), Store, IbsCbsRates.TestYear2026));

        return new NfceDocument(
            Emitter, Series: 1, Number: 1457, RandomCode: 12345678, IssuedAt, mode, NfceDocument.Homologation,
            [Item(1, "C", coffee, 2, 9.90m, 0m), Item(2, "B", beer, 6, 4.79m, 1.00m)],
            [new NfcePayment(PaymentCode.Debit, 20m, "A1B2C3"), new NfcePayment(PaymentCode.Cash, 50m)],
            Change: 2.46m,
            ContingencySince: mode == EmissionMode.OfflineContingency ? IssuedAt.AddMinutes(-10) : null);
    }

    private static X509Certificate2 TestA1()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=LOJA DEMO LTDA:12345678000195", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    // --- access key -------------------------------------------------------------

    [Theory]
    [InlineData("123", 6)]   // 3x2 + 2x3 + 1x4 = 16; 16 mod 11 = 5; 11 - 5
    [InlineData("6", 0)]     // remainder 1 -> 0
    [InlineData("5", 1)]     // 10 mod 11 = 10 -> 1
    public void CheckDigit_IsModulo11(string digits, int expected) => Assert.Equal(expected, AccessKey.CheckDigit(digits));

    [Fact]
    public void TheKey_CarriesWhatIdentifiesTheDocument()
    {
        var key = Document().Key;

        Assert.Equal(44, key.Value.Length);
        Assert.StartsWith("352611" + Emitter.Cnpj + "65001000001457" + "1" + "12345678", key.Value, StringComparison.Ordinal);
        Assert.Equal((35, 65, 1, 1457L, EmissionMode.Normal), (key.StateCode, key.Model, key.Series, key.Number, key.Mode));
        Assert.Equal(key, AccessKey.Parse(key.Value));
    }

    [Fact]
    public void ATamperedKey_IsRejected()
    {
        var value = Document().Key.Value;
        var tampered = value[..30] + (value[30] == '9' ? '0' : (char)(value[30] + 1)) + value[31..];

        Assert.Throws<FormatException>(() => AccessKey.Parse(tampered));
    }

    [Fact]
    public void Contingency_IsInTheKeyItself()
    {
        Assert.Equal(EmissionMode.OfflineContingency, Document(EmissionMode.OfflineContingency).Key.Mode);
        Assert.NotEqual(Document().Key, Document(EmissionMode.OfflineContingency).Key);
    }

    // --- XML -----------------------------------------------------------------------

    [Fact]
    public void TheXml_HasTheTotalsTheItemsAddUpTo()
    {
        var xml = NfceXmlBuilder.Build(Document());
        var tot = xml.Descendants(Ns + "ICMSTot").Single();

        Assert.Equal("48.54", tot.Element(Ns + "vProd")!.Value); // 19.80 + 28.74
        Assert.Equal("1.00", tot.Element(Ns + "vDesc")!.Value);
        Assert.Equal("47.54", tot.Element(Ns + "vNF")!.Value);
        Assert.Equal("3.56", tot.Element(Ns + "vICMS")!.Value);   // only the coffee is taxed
        Assert.Equal("NFe" + Document().Key.Value, xml.Root!.Element(Ns + "infNFe")!.Attribute("Id")!.Value);
    }

    [Fact]
    public void EachItem_GetsTheIcmsGroupOfItsCst()
    {
        var det = NfceXmlBuilder.Build(Document()).Descendants(Ns + "det").ToList();

        Assert.NotNull(det[0].Descendants(Ns + "ICMS00").SingleOrDefault());
        Assert.NotNull(det[1].Descendants(Ns + "ICMS60").SingleOrDefault());
        Assert.Equal("04", det[1].Descendants(Ns + "PISNT").Single().Element(Ns + "CST")!.Value);
        Assert.Equal("9.9000000000", det[0].Descendants(Ns + "vUnCom").Single().Value); // vUnCom keeps 10 decimals
        Assert.NotNull(det[0].Descendants(Ns + "IBSCBS").SingleOrDefault());
    }

    [Fact]
    public void AContingencyDocument_SaysSinceWhenAndWhy()
    {
        var ide = NfceXmlBuilder.Build(Document(EmissionMode.OfflineContingency)).Descendants(Ns + "ide").Single();

        Assert.Equal("9", ide.Element(Ns + "tpEmis")!.Value);
        Assert.NotNull(ide.Element(Ns + "dhCont"));
        Assert.NotNull(ide.Element(Ns + "xJust"));
    }

    [Fact]
    public void Payments_CarryTheCardGroup_AndTheChange()
    {
        var pag = NfceXmlBuilder.Build(Document()).Descendants(Ns + "pag").Single();

        Assert.Equal(["04", "01"], pag.Elements(Ns + "detPag").Select(d => d.Element(Ns + "tPag")!.Value));
        Assert.Equal("A1B2C3", pag.Descendants(Ns + "cAut").Single().Value);
        Assert.Equal("2.46", pag.Element(Ns + "vTroco")!.Value);
    }

    // --- signature ------------------------------------------------------------------

    [Fact]
    public void ASignedDocument_Verifies()
    {
        using var a1 = TestA1();

        var signed = NfeSigner.Sign(NfceXmlBuilder.Build(Document()), a1);

        Assert.True(NfeSigner.Verify(signed.Document));
        Assert.Equal("#NFe" + Document().Key.Value,
            signed.Document.Descendants(XNamespace.Get("http://www.w3.org/2000/09/xmldsig#") + "Reference").Single().Attribute("URI")!.Value);
    }

    [Fact]
    public void ChangingAValueAfterSigning_BreaksTheSignature()
    {
        using var a1 = TestA1();
        var signed = NfeSigner.Sign(NfceXmlBuilder.Build(Document()), a1).Document;

        signed.Descendants(Ns + "vNF").Single().Value = "1.00";

        Assert.False(NfeSigner.Verify(signed));
    }

    // --- QR Code --------------------------------------------------------------------

    [Fact]
    public void TheOnlineQrCode_IsKeyVersionEnvironmentTokenAndHash()
    {
        var key = Document().Key;

        var qr = NfceQrCode.Online(new Uri("https://www.homologacao.nfce.fazenda.sp.gov.br/qrcode"), key, 2, 1, "CSC-SECRET");

        var p = qr.Split("?p=")[1].Split('|');
        Assert.Equal([key.Value, "2", "2", "1"], p[..4]);
        Assert.Matches("^[0-9A-F]{40}$", p[4]);
        Assert.Equal(qr, NfceQrCode.Online(new Uri("https://www.homologacao.nfce.fazenda.sp.gov.br/qrcode"), key, 2, 1, "CSC-SECRET"));
        Assert.NotEqual(qr, NfceQrCode.Online(new Uri("https://www.homologacao.nfce.fazenda.sp.gov.br/qrcode"), key, 2, 1, "OTHER"));
    }

    [Fact]
    public void TheOfflineQrCode_AlsoCarriesDayTotalAndDigest()
    {
        using var a1 = TestA1();
        var doc = Document(EmissionMode.OfflineContingency);
        var signed = NfeSigner.Sign(NfceXmlBuilder.Build(doc), a1);

        var qr = NfceQrCode.Offline(new Uri("https://www.homologacao.nfce.fazenda.sp.gov.br/qrcode"), doc.Key, 2, doc.IssuedAt, doc.Total, signed.DigestValue, 1, "CSC-SECRET");

        var p = qr.Split("?p=")[1].Split('|');
        Assert.Equal(8, p.Length);
        Assert.Equal(("15", "47.54"), (p[3], p[4]));
        Assert.Equal(40, p[5].Length); // hex of the SHA-1 digest
    }
}
