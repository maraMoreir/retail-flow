using System.Xml.Linq;
using RetailFlow.Fiscal.Danfe;
using RetailFlow.Fiscal.Nfce;

namespace RetailFlow.UnitTests.Fiscal;

/// <summary>The DANFE preview reads everything from the XML - what SEFAZ holds, not what the sale says.</summary>
public class DanfeViewTests
{
    private static readonly XNamespace Ns = NfceXmlBuilder.Ns;

    [Fact]
    public void ItReads_TheItemsTotalsAndPayments_OfTheDocument()
    {
        var doc = NfceDocumentTests.Document();
        var danfe = DanfeView.Read(NfceXmlBuilder.Build(doc));

        Assert.Equal((65, doc.Key.Value, 1, 1457L), (danfe.Model, danfe.AccessKey, danfe.Series, danfe.Number));
        Assert.Equal("LOJA DEMO LTDA", danfe.Emitter.Name);
        Assert.Equal(["CAFE 500G", "CERVEJA LATA"], danfe.Items.Select(i => i.Description));
        Assert.Equal(doc.Total, danfe.Totals.Total);
        Assert.Equal(doc.Total, danfe.Items.Sum(i => i.Total) - danfe.Totals.Discount);
        Assert.Equal(["Cartão de débito", "Dinheiro"], danfe.Payments.Select(p => p.Description));
        Assert.Equal(2.46m, danfe.Change);
        Assert.NotNull(danfe.Totals.Cbs);
        Assert.True(danfe.IsHomologation);
        Assert.False(danfe.IssuedInContingency);
        Assert.Null(danfe.Protocol);
        Assert.Equal(11, danfe.FormattedKey.Split(' ').Length);
    }

    [Fact]
    public void FromNfeProc_ItAlsoHasTheProtocolAndTheQrCode()
    {
        var nfe = NfceXmlBuilder.Build(NfceDocumentTests.Document(EmissionMode.OfflineContingency)).Root!;
        nfe.Add(new XElement(Ns + "infNFeSupl",
            new XElement(Ns + "qrCode", "https://www.homologacao.nfce.fazenda.sp.gov.br/qrcode?p=123"),
            new XElement(Ns + "urlChave", "https://www.homologacao.nfce.fazenda.sp.gov.br/consulta")));
        var proc = new XDocument(new XElement(Ns + "nfeProc", new XAttribute("versao", "4.00"), nfe,
            new XElement(Ns + "protNFe", new XElement(Ns + "infProt",
                new XElement(Ns + "dhRecbto", "2026-11-15T10:31:02-03:00"), new XElement(Ns + "nProt", "135260000000001")))));

        var danfe = DanfeView.Read(proc);

        Assert.Equal("135260000000001", danfe.Protocol);
        Assert.Equal(new DateTimeOffset(2026, 11, 15, 10, 31, 2, TimeSpan.FromHours(-3)), danfe.AuthorizedAt);
        Assert.StartsWith("https://", danfe.QrCode, StringComparison.Ordinal);
        Assert.True(danfe.IssuedInContingency);
    }

    [Fact]
    public void SomethingThatIsNotAnNfe_IsAFormatError() =>
        Assert.Throws<FormatException>(() => DanfeView.Read(XDocument.Parse("<evento xmlns=\"http://www.portalfiscal.inf.br/nfe\"/>")));

    [Theory]
    [InlineData(65, "SP", 30)]
    [InlineData(65, "RS", 60)]   // configured per state
    [InlineData(65, "MG", 30)]   // not configured: the default
    [InlineData(55, "SP", 1440)] // NF-e: the national 24 hours
    public void TheCancellationWindow_IsPerModelAndState(int model, string state, int minutes)
    {
        var perState = new Dictionary<string, FiscalDeadlines> { ["RS"] = FiscalDeadlines.Default with { CancellationWindow = TimeSpan.FromHours(1) } };
        Assert.Equal(TimeSpan.FromMinutes(minutes), FiscalWindows.Cancellation(model, state, perState));
    }

    [Theory]
    [InlineData(2026, 11, "2026-12-10")]
    [InlineData(2026, 12, "2027-01-10")]
    public void ASkippedNumber_IsInutilisedByThe10thOfTheNextMonth(int year, int month, string due) =>
        Assert.Equal(DateOnly.Parse(due, System.Globalization.CultureInfo.InvariantCulture), FiscalWindows.InutilizationDue(year, month));

    [Fact]
    public void StateCodes_GoBothWays()
    {
        Assert.Equal("SP", BrazilianStates.Abbreviation(35));
        Assert.Equal(43, BrazilianStates.CodeOf("rs"));
        Assert.Throws<ArgumentOutOfRangeException>(() => BrazilianStates.CodeOf("XX"));
    }
}
