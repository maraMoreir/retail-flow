using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Nfe;
using RetailFlow.Fiscal.Signing;

namespace RetailFlow.UnitTests.Fiscal;

/// <summary>
/// The return NF-e (ADR-0017), built from the authorised NFC-e: model 55, entry, purpose
/// "devolução", referencing the original, with amounts scaled to what came back.
/// </summary>
public class ReturnNfeTests
{
    private static readonly XNamespace Ns = NfceXmlBuilder.Ns;
    private static readonly DateTimeOffset ReturnedAt = new(2026, 11, 20, 15, 0, 0, TimeSpan.FromHours(-3));

    private static readonly Emitter Emitter = new(
        "12345678000195", "LOJA DEMO LTDA", "123456789110", 3,
        new Address("Rua A", "100", "Centro", 3550308, "Sao Paulo", "SP", "01001000"), StateCode: 35);

    private static readonly ReturnConsumer Consumer = new(
        "12345678909", "MARIA DA SILVA", new Address("Rua B", "20", "Vila Nova", 3550308, "Sao Paulo", "SP", "02002000"));

    /// <summary>Item 1: coffee 2 × 9.90, CFOP 5102, ICMS 18%. Item 2: beer 6 × 4.79 with 1.00 off, CFOP 5405, ICMS-ST withheld.</summary>
    private static XDocument Original() => NfceXmlBuilder.Build(NfceDocumentTests.Document());

    private static (XDocument Doc, AccessKey Key) Build(params ReturnedNfceItem[] items) => ReturnNfeBuilder.Build(new ReturnNfeRequest(
        Emitter, Series: 2, Number: 31, RandomCode: 87654321, ReturnedAt, NfceDocument.Homologation, Consumer, Original(), items, "arrependimento"));

    private static string Text(XContainer scope, string name) => (string)scope.Descendants(Ns + name).First();

    private static decimal Number(XContainer scope, string name) => decimal.Parse(Text(scope, name), CultureInfo.InvariantCulture);

    [Fact]
    public void ItIsAnEntryNfe_ForReturn_ReferencingTheOriginalNfce()
    {
        var originalKey = NfceDocumentTests.Document().Key;
        var (doc, key) = Build(new ReturnedNfceItem(1, 1m));
        var ide = doc.Descendants(Ns + "ide").Single();

        Assert.Equal((55, 2, 31L), (key.Model, key.Series, key.Number));
        Assert.Equal("NFe" + key.Value, (string)doc.Descendants(Ns + "infNFe").Single().Attribute("Id")!);
        Assert.Equal(("55", "0", "4", "DEVOLUCAO DE VENDA"), (Text(ide, "mod"), Text(ide, "tpNF"), Text(ide, "finNFe"), Text(ide, "natOp")));
        Assert.Equal(originalKey.Value, Text(ide, "refNFe"));
        Assert.Equal(("12345678909", "9"), (Text(doc.Descendants(Ns + "dest").Single(), "CPF"), Text(doc.Descendants(Ns + "dest").Single(), "indIEDest")));
        Assert.Equal(("90", 0m), (Text(doc.Descendants(Ns + "pag").Single(), "tPag"), Number(doc.Descendants(Ns + "pag").Single(), "vPag")));
        Assert.Contains(originalKey.Value, Text(doc, "infCpl"), StringComparison.Ordinal);
    }

    [Fact]
    public void HalfOfATaxedItem_ScalesTheBase_AndRecomputesTheTaxFromIt()
    {
        var original = Original().Descendants(Ns + "det").First();
        var (doc, _) = Build(new ReturnedNfceItem(1, 1m));
        var det = doc.Descendants(Ns + "det").Single();
        var icms = det.Descendants(Ns + "ICMS00").Single();

        Assert.Equal(("1202", "1.0000", 9.90m), (Text(det, "CFOP"), Text(det, "qCom"), Number(det, "vProd")));
        Assert.Equal(decimal.Round(Number(original.Descendants(Ns + "ICMS00").Single(), "vBC") / 2, 2), Number(icms, "vBC"));
        Assert.Equal(decimal.Round(Number(icms, "vBC") * 0.18m, 2), Number(icms, "vICMS"));
        Assert.Equal(50m, Number(det, "pDevol"));
        Assert.Equal(9.90m, Number(doc.Descendants(Ns + "ICMSTot").Single(), "vNF"));
        Assert.Equal(Number(icms, "vICMS"), Number(doc.Descendants(Ns + "ICMSTot").Single(), "vICMS"));
    }

    [Fact]
    public void AnItemWithStWithheld_KeepsItsCst_AndTakesItsShareOfTheDiscount()
    {
        var (doc, _) = Build(new ReturnedNfceItem(2, 3m));
        var det = doc.Descendants(Ns + "det").Single();
        var total = doc.Descendants(Ns + "ICMSTot").Single();

        Assert.Equal("1411", Text(det, "CFOP"));
        Assert.Single(det.Descendants(Ns + "ICMS60"));
        Assert.Equal((14.37m, 0.50m), (Number(det, "vProd"), Number(det, "vDesc")));
        Assert.Equal((14.37m, 0.50m, 13.87m), (Number(total, "vProd"), Number(total, "vDesc"), Number(total, "vNF")));
    }

    [Fact]
    public void TheWholeSale_ComesBackToTheCent()
    {
        var originalTotal = Number(Original().Descendants(Ns + "ICMSTot").Single(), "vNF");

        var (doc, _) = Build(new ReturnedNfceItem(1, 2m), new ReturnedNfceItem(2, 6m));

        Assert.Equal(originalTotal, Number(doc.Descendants(Ns + "ICMSTot").Single(), "vNF"));
        Assert.Equal([1, 2], doc.Descendants(Ns + "det").Select(d => (int)d.Attribute("nItem")!));
    }

    [Fact]
    public void MoreThanWasSold_OrAnItemNotOnTheOriginal_IsRefused()
    {
        Assert.Throws<ArgumentException>(() => Build(new ReturnedNfceItem(1, 3m)));
        Assert.Throws<ArgumentException>(() => Build(new ReturnedNfceItem(9, 1m)));
    }

    [Fact]
    public void ASaleCfopWithoutAReturnMapping_StopsInsteadOfGuessing()
    {
        var original = Original();
        original.Descendants(Ns + "CFOP").First().Value = "5949";

        Assert.Throws<InvalidOperationException>(() => ReturnNfeBuilder.Build(new ReturnNfeRequest(
            Emitter, 2, 31, 87654321, ReturnedAt, NfceDocument.Homologation, Consumer, original, [new ReturnedNfceItem(1, 1m)], "defeito")));
    }

    [Fact]
    public void TheStore_AndItsLocalTime_AreReadFromTheOriginal()
    {
        var original = Original();

        Assert.Equal(Emitter, ReturnNfeBuilder.EmitterOf(original));
        Assert.Equal(new DateTimeOffset(2026, 11, 15, 10, 30, 0, TimeSpan.FromHours(-3)), ReturnNfeBuilder.IssuedAtOf(original));
    }

    [Fact]
    public void ItSignsAndVerifies_LikeAnyNfe()
    {
        var (doc, _) = Build(new ReturnedNfceItem(1, 1m));
        using var rsa = RSA.Create(2048);
        using var a1 = new CertificateRequest("CN=LOJA DEMO LTDA:12345678000195", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        var signed = NfeSigner.Sign(doc, a1);

        Assert.True(NfeSigner.Verify(signed.Document));
    }
}
