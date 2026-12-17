using System.Globalization;
using System.Xml.Linq;
using RetailFlow.Fiscal.Taxation;

namespace RetailFlow.Fiscal.Nfce;

/// <summary>
/// Builds the NFC-e XML, layout 4.00, model 65. Element order follows the XSD - SEFAZ
/// validates the schema before any business rule, and an element out of place is a
/// rejection (cStat 225) no matter how right the values are.
///
/// The IBSCBS groups follow NT 2025.002 (reforma tributária, informative in 2026). The
/// technical notes are still being revised; the XSD in force must be checked in
/// homologação before production, as for any layout change.
/// </summary>
public static class NfceXmlBuilder
{
    public static readonly XNamespace Ns = "http://www.portalfiscal.inf.br/nfe";

    public const string Version = "4.00";
    public const string ApplicationVersion = "RetailFlow 1.0";

    public static XDocument Build(NfceDocument doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        if (doc.Items.Count == 0) throw new ArgumentException("An NFC-e needs at least one item.", nameof(doc));
        var key = doc.Key;

        var infNFe = new XElement(Ns + "infNFe",
            new XAttribute("Id", "NFe" + key.Value),
            new XAttribute("versao", Version),
            Ide(doc, key),
            Emit(doc.Emitter),
            doc.ConsumerCpf is null ? null : new XElement(Ns + "dest", new XElement(Ns + "CPF", doc.ConsumerCpf)),
            doc.Items.Select((item, i) => Det(i + 1, item, doc.Emitter)),
            Total(doc),
            new XElement(Ns + "transp", new XElement(Ns + "modFrete", 9)),
            Pag(doc),
            doc.AdditionalInfo is null ? null : new XElement(Ns + "infAdic", new XElement(Ns + "infCpl", doc.AdditionalInfo)));

        return new XDocument(new XDeclaration("1.0", "UTF-8", null), new XElement(Ns + "NFe", infNFe));
    }

    private static XElement Ide(NfceDocument doc, AccessKey key) => new(Ns + "ide",
        E("cUF", doc.Emitter.StateCode.ToString("00", CultureInfo.InvariantCulture)),
        E("cNF", doc.RandomCode.ToString("00000000", CultureInfo.InvariantCulture)),
        E("natOp", "VENDA"),
        E("mod", NfceDocument.Model),
        E("serie", doc.Series),
        E("nNF", doc.Number),
        E("dhEmi", DateTime(doc.IssuedAt)),
        E("tpNF", 1),
        E("idDest", 1),
        E("cMunFG", doc.Emitter.Address.CityCode),
        E("tpImp", 4),          // DANFE NFC-e
        E("tpEmis", (int)doc.Mode),
        E("cDV", key.Digit),
        E("tpAmb", doc.Environment),
        E("finNFe", 1),
        E("indFinal", 1),       // consumer
        E("indPres", 1),        // in person
        E("procEmi", 0),
        E("verProc", ApplicationVersion),
        doc.Mode == EmissionMode.OfflineContingency ? E("dhCont", DateTime(doc.ContingencySince ?? doc.IssuedAt)) : null,
        doc.Mode == EmissionMode.OfflineContingency ? E("xJust", doc.ContingencyReason ?? "SEFAZ indisponivel - contingencia offline") : null);

    private static XElement Emit(Emitter e) => new(Ns + "emit",
        E("CNPJ", e.Cnpj),
        E("xNome", e.Name),
        new XElement(Ns + "enderEmit",
            E("xLgr", e.Address.Street),
            E("nro", e.Address.Number),
            E("xBairro", e.Address.District),
            E("cMun", e.Address.CityCode),
            E("xMun", e.Address.City),
            E("UF", e.Address.State),
            E("CEP", e.Address.ZipCode),
            E("cPais", 1058),
            E("xPais", "Brasil")),
        E("IE", e.StateRegistration),
        E("CRT", e.Crt));

    private static XElement Det(int number, NfceItem item, Emitter emitter)
    {
        var c = item.Classification;
        var prod = new XElement(Ns + "prod",
            E("cProd", item.ProductCode),
            E("cEAN", item.Gtin ?? "SEM GTIN"),
            E("xProd", item.Description),
            E("NCM", c.Ncm),
            c.Cest is null ? null : E("CEST", c.Cest),
            E("CFOP", item.Taxes.Cfop),
            E("uCom", item.Unit),
            E("qCom", Qty(item.Quantity)),
            E("vUnCom", Unit(item.UnitPrice)),
            E("vProd", Money(item.Gross)),
            E("cEANTrib", item.Gtin ?? "SEM GTIN"),
            E("uTrib", item.Unit),
            E("qTrib", Qty(item.Quantity)),
            E("vUnTrib", Unit(item.UnitPrice)),
            item.Discount > 0m ? E("vDesc", Money(item.Discount)) : null,
            E("indTot", 1));

        var imposto = new XElement(Ns + "imposto",
            item.Taxes.ApproximateTotal > 0m ? E("vTotTrib", Money(item.Taxes.ApproximateTotal)) : null,
            Icms(item, emitter),
            PisCofins("PIS", item.Taxes.Of(TaxEngine.PisTax)),
            PisCofins("COFINS", item.Taxes.Of(TaxEngine.CofinsTax)),
            IbsCbs(item.Taxes));

        return new XElement(Ns + "det", new XAttribute("nItem", number), prod, imposto);
    }

    private static XElement Icms(NfceItem item, Emitter emitter)
    {
        var icms = item.Taxes.Of(TaxEngine.IcmsTax);
        var fcp = item.Taxes.Taxes.FirstOrDefault(t => t.Tax == TaxEngine.FcpTax);
        var orig = E("orig", item.Classification.Origin);

        XElement group = emitter.Crt == 1
            ? new XElement(Ns + "ICMSSN" + icms.Code, orig, E("CSOSN", icms.Code))
            : icms.Code switch
            {
                "00" => new XElement(Ns + "ICMS00", orig, E("CST", "00"), E("modBC", 3), E("vBC", Money(icms.Base)),
                    E("pICMS", Rate(icms.Rate)), E("vICMS", Money(icms.Value)),
                    fcp is null ? null : E("pFCP", Rate(fcp.Rate)), fcp is null ? null : E("vFCP", Money(fcp.Value))),
                "20" => new XElement(Ns + "ICMS20", orig, E("CST", "20"), E("modBC", 3),
                    E("pRedBC", Rate(item.Classification.IcmsBaseReduction)), E("vBC", Money(icms.Base)),
                    E("pICMS", Rate(icms.Rate)), E("vICMS", Money(icms.Value)),
                    fcp is null ? null : E("vBCFCP", Money(fcp.Base)), fcp is null ? null : E("pFCP", Rate(fcp.Rate)),
                    fcp is null ? null : E("vFCP", Money(fcp.Value))),
                "40" or "41" => new XElement(Ns + "ICMS40", orig, E("CST", icms.Code)),
                "60" => new XElement(Ns + "ICMS60", orig, E("CST", "60")),
                _ => throw new InvalidOperationException($"No ICMS group for CST {icms.Code}."),
            };

        return new XElement(Ns + "ICMS", group);
    }

    private static XElement PisCofins(string tax, TaxLine line)
    {
        var p = tax == "PIS" ? "PIS" : "COFINS";
        XElement group = line.Code switch
        {
            "01" => new XElement(Ns + (p + "Aliq"), E("CST", "01"), E("vBC", Money(line.Base)), E("p" + p, Rate(line.Rate)), E("v" + p, Money(line.Value))),
            "04" or "06" => new XElement(Ns + (p + "NT"), E("CST", line.Code)),
            _ => new XElement(Ns + (p + "Outr"), E("CST", line.Code), E("vBC", Money(line.Base)), E("p" + p, Rate(line.Rate)), E("v" + p, Money(line.Value))),
        };
        return new XElement(Ns + p, group);
    }

    private static XElement? IbsCbs(ItemTaxes taxes)
    {
        var cbs = taxes.Taxes.FirstOrDefault(t => t.Tax == TaxEngine.CbsTax);
        if (cbs is null) return null;
        var uf = taxes.Of(TaxEngine.IbsStateTax);
        var mun = taxes.Of(TaxEngine.IbsMunicipalTax);

        return new XElement(Ns + "IBSCBS",
            E("CST", cbs.Code),
            E("cClassTrib", "000001"),
            new XElement(Ns + "gIBSCBS",
                E("vBC", Money(cbs.Base)),
                new XElement(Ns + "gIBSUF", E("pIBSUF", Rate(uf.Rate)), E("vIBSUF", Money(uf.Value))),
                new XElement(Ns + "gIBSMun", E("pIBSMun", Rate(mun.Rate)), E("vIBSMun", Money(mun.Value))),
                E("vIBS", Money(uf.Value + mun.Value)),
                new XElement(Ns + "gCBS", E("pCBS", Rate(cbs.Rate)), E("vCBS", Money(cbs.Value)))));
    }

    private static XElement Total(NfceDocument doc)
    {
        decimal Sum(string tax) => doc.Items.Sum(i => i.Taxes.Taxes.Where(t => t.Tax == tax).Sum(t => t.Value));
        decimal IcmsBase() => doc.Items.Sum(i => i.Taxes.Taxes.Where(t => t.Tax == TaxEngine.IcmsTax).Sum(t => t.Base));
        var approximate = doc.Items.Sum(i => i.Taxes.ApproximateTotal);
        var hasIbsCbs = doc.Items.Any(i => i.Taxes.Taxes.Any(t => t.Tax == TaxEngine.CbsTax));

        return new XElement(Ns + "total",
            new XElement(Ns + "ICMSTot",
                E("vBC", Money(IcmsBase())),
                E("vICMS", Money(Sum(TaxEngine.IcmsTax))),
                E("vICMSDeson", Money(0m)),
                E("vFCP", Money(Sum(TaxEngine.FcpTax))),
                E("vBCST", Money(0m)),
                E("vST", Money(0m)),
                E("vFCPST", Money(0m)),
                E("vFCPSTRet", Money(0m)),
                E("vProd", Money(doc.Products)),
                E("vFrete", Money(0m)),
                E("vSeg", Money(0m)),
                E("vDesc", Money(doc.Discounts)),
                E("vII", Money(0m)),
                E("vIPI", Money(0m)),
                E("vIPIDevol", Money(0m)),
                E("vPIS", Money(Sum(TaxEngine.PisTax))),
                E("vCOFINS", Money(Sum(TaxEngine.CofinsTax))),
                E("vOutro", Money(0m)),
                E("vNF", Money(doc.Total)),
                approximate > 0m ? E("vTotTrib", Money(approximate)) : null),
            hasIbsCbs
                ? IbsCbsTotals(
                    doc.Items.Sum(i => i.Taxes.Taxes.Where(t => t.Tax == TaxEngine.CbsTax).Sum(t => t.Base)),
                    Sum(TaxEngine.IbsStateTax), Sum(TaxEngine.IbsMunicipalTax), Sum(TaxEngine.CbsTax))
                : null);
    }

    /// <summary>
    /// IBSCBSTot as the layout in force has it (PL 010i, TIBSCBSMonoTot): IBS split into its
    /// state and municipal parts, each with deferral and tax refund, then the presumed
    /// credits. Retail sales here have no deferral, refund or presumed credit, so those are
    /// zero - present because the schema requires them, not because they were computed.
    /// </summary>
    internal static XElement IbsCbsTotals(decimal taxBase, decimal ibsState, decimal ibsMunicipal, decimal cbs) =>
        new(Ns + "IBSCBSTot",
            E("vBCIBSCBS", Money(taxBase)),
            new XElement(Ns + "gIBS",
                new XElement(Ns + "gIBSUF", E("vDif", Money(0m)), E("vDevTrib", Money(0m)), E("vIBSUF", Money(ibsState))),
                new XElement(Ns + "gIBSMun", E("vDif", Money(0m)), E("vDevTrib", Money(0m)), E("vIBSMun", Money(ibsMunicipal))),
                E("vIBS", Money(ibsState + ibsMunicipal)),
                E("vCredPres", Money(0m)),
                E("vCredPresCondSus", Money(0m))),
            new XElement(Ns + "gCBS",
                E("vDif", Money(0m)), E("vDevTrib", Money(0m)), E("vCBS", Money(cbs)),
                E("vCredPres", Money(0m)), E("vCredPresCondSus", Money(0m))));

    private static XElement Pag(NfceDocument doc) => new(Ns + "pag",
        doc.Payments.Select(p => new XElement(Ns + "detPag",
            E("tPag", ((int)p.Code).ToString("00", CultureInfo.InvariantCulture)),
            E("vPag", Money(p.Amount)),
            p.Code is PaymentCode.Credit or PaymentCode.Debit
                ? new XElement(Ns + "card", E("tpIntegra", 1), p.AuthorizationCode is null ? null : E("cAut", p.AuthorizationCode))
                : null)),
        doc.Change > 0m ? E("vTroco", Money(doc.Change)) : null);

    private static XElement E(string name, object value) => new(Ns + name, value);

    private static string Money(decimal v) => decimal.Round(v, 2, MidpointRounding.ToEven).ToString("0.00", CultureInfo.InvariantCulture);

    private static string Rate(decimal v) => v.ToString("0.0000", CultureInfo.InvariantCulture);

    private static string Qty(decimal v) => v.ToString("0.0000", CultureInfo.InvariantCulture);

    private static string Unit(decimal v) => v.ToString("0.0000000000", CultureInfo.InvariantCulture);

    private static string DateTime(DateTimeOffset v) => v.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
}
