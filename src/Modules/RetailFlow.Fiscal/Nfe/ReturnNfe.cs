using System.Globalization;
using System.Xml.Linq;
using RetailFlow.Fiscal.Nfce;

namespace RetailFlow.Fiscal.Nfe;

/// <summary>Who brought the goods back. An NF-e (model 55) names its counterparty, address included.</summary>
public sealed record ReturnConsumer(string Cpf, string Name, Address Address);

/// <summary>One item of the original NFC-e (its nItem) and how much of it came back.</summary>
public sealed record ReturnedNfceItem(int OriginalItem, decimal Quantity);

/// <summary>Everything a return NF-e needs: the store, its numbering, the consumer and the authorised original.</summary>
public sealed record ReturnNfeRequest(
    Emitter Emitter,
    int Series,
    long Number,
    int RandomCode,
    DateTimeOffset IssuedAt,
    int Environment,
    ReturnConsumer Consumer,
    XDocument OriginalNfce,
    IReadOnlyList<ReturnedNfceItem> Items,
    string Reason);

/// <summary>
/// The return of a consumer sale (ADR-0017): an NF-e, model 55, of entry (tpNF 0), purpose
/// "devolução" (finNFe 4), issued by the store and referencing the original NFC-e key.
///
/// Built from the authorised NFC-e XML, not from the catalog: a return must mirror what
/// was declared on the sale - same description, NCM, origin and tax situation - and the
/// catalog may have changed since. What changes is the CFOP (sale → return of sale), the
/// quantity, and every amount, which is scaled to the share returned and recomputed from
/// base × rate so each line still adds up. No payment moves on the document (tPag 90):
/// the refund is a payment-side matter.
///
/// To validate with the tax team before production, like the rest of the tax matrix:
/// the CFOP mapping below, and whether the state requires consumer identification
/// beyond CPF, name and address for this document.
/// </summary>
public static class ReturnNfeBuilder
{
    public const int Model = 55;

    private static readonly XNamespace Ns = NfceXmlBuilder.Ns;

    /// <summary>Sale CFOP → return-of-sale CFOP, within the state (the only case a store counter sees).</summary>
    private static readonly Dictionary<string, string> ReturnCfop = new()
    {
        ["5101"] = "1201", // own production
        ["5102"] = "1202", // goods bought for resale
        ["5403"] = "1410", // own production, ICMS-ST as substitute
        ["5405"] = "1411", // goods with ICMS-ST already withheld
    };

    /// <summary>Money fields that are not recomputed from base × rate: scaled to the share returned.</summary>
    private static readonly HashSet<string> Scaled = ["vBC", "vBCFCP", "vTotTrib"];

    /// <summary>Value ← base × rate pairs inside the tax groups; the first base found wins (FCP uses vBCFCP when the group has one, the ICMS base otherwise).</summary>
    private static readonly (string Rate, string Value, string[] Bases)[] Recomputed =
    [
        ("pICMS", "vICMS", ["vBC"]), ("pFCP", "vFCP", ["vBCFCP", "vBC"]), ("pPIS", "vPIS", ["vBC"]), ("pCOFINS", "vCOFINS", ["vBC"]),
        ("pIBSUF", "vIBSUF", ["vBC"]), ("pIBSMun", "vIBSMun", ["vBC"]), ("pCBS", "vCBS", ["vBC"]),
    ];

    public static (XDocument Document, AccessKey Key) Build(ReturnNfeRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Items.Count == 0) throw new ArgumentException("A return NF-e needs at least one item.", nameof(request));

        var original = request.OriginalNfce.Root?.Element(Ns + "infNFe") ?? throw new ArgumentException("Not an NF-e/NFC-e document.", nameof(request));
        var originalKey = AccessKey.Parse(((string?)original.Attribute("Id") ?? string.Empty).Replace("NFe", string.Empty, StringComparison.Ordinal));
        var originalItems = original.Elements(Ns + "det").ToDictionary(d => (int)d.Attribute("nItem")!);
        var key = AccessKey.Compose(request.Emitter.StateCode, request.IssuedAt, request.Emitter.Cnpj, Model, request.Series,
            request.Number, EmissionMode.Normal, request.RandomCode);

        var dets = request.Items.Select((item, i) => Det(i + 1, item, originalItems)).ToList();

        var infNFe = new XElement(Ns + "infNFe",
            new XAttribute("Id", "NFe" + key.Value),
            new XAttribute("versao", NfceXmlBuilder.Version),
            Ide(request, key, originalKey),
            new XElement(original.Element(Ns + "emit")!),
            Dest(request.Consumer),
            dets,
            Total(dets),
            new XElement(Ns + "transp", E("modFrete", 9)),
            new XElement(Ns + "pag", new XElement(Ns + "detPag", E("tPag", "90"), E("vPag", Money(0m)))),
            new XElement(Ns + "infAdic", E("infCpl",
                $"Devolucao de venda ao consumidor. NFC-e de origem: {originalKey.Value}. Motivo: {request.Reason}")));

        return (new XDocument(new XDeclaration("1.0", "UTF-8", null), new XElement(Ns + "NFe", infNFe)), key);
    }

    /// <summary>
    /// The store as the original NFC-e declared it. The return is issued by the same store
    /// under the same identity, so it is read from the authorised document rather than from
    /// configuration that may have moved on since the sale.
    /// </summary>
    public static Emitter EmitterOf(XDocument original)
    {
        ArgumentNullException.ThrowIfNull(original);
        var infNFe = original.Root?.Element(Ns + "infNFe") ?? throw new ArgumentException("Not an NF-e/NFC-e document.", nameof(original));
        var emit = infNFe.Element(Ns + "emit") ?? throw new ArgumentException("The document has no emitter.", nameof(original));
        var address = emit.Element(Ns + "enderEmit") ?? throw new ArgumentException("The emitter has no address.", nameof(original));
        string Text(XElement scope, string name) => (string?)scope.Element(Ns + name) ?? throw new ArgumentException($"The emitter has no {name}.", nameof(original));
        int Number(XElement scope, string name) => int.Parse(Text(scope, name), CultureInfo.InvariantCulture);

        return new Emitter(
            Text(emit, "CNPJ"), Text(emit, "xNome"), Text(emit, "IE"), Number(emit, "CRT"),
            new Address(Text(address, "xLgr"), Text(address, "nro"), Text(address, "xBairro"), Number(address, "cMun"),
                Text(address, "xMun"), Text(address, "UF"), Text(address, "CEP")),
            Number(infNFe.Element(Ns + "ide")!, "cUF"));
    }

    /// <summary>When the original was issued, with the store's UTC offset - the return is dated in the same local time.</summary>
    public static DateTimeOffset IssuedAtOf(XDocument original)
    {
        ArgumentNullException.ThrowIfNull(original);
        var dhEmi = original.Descendants(Ns + "dhEmi").FirstOrDefault() ?? throw new ArgumentException("The document has no dhEmi.", nameof(original));
        return DateTimeOffset.Parse((string)dhEmi, CultureInfo.InvariantCulture);
    }

    private static XElement Ide(ReturnNfeRequest r, AccessKey key, AccessKey original) => new(Ns + "ide",
        E("cUF", r.Emitter.StateCode.ToString("00", CultureInfo.InvariantCulture)),
        E("cNF", r.RandomCode.ToString("00000000", CultureInfo.InvariantCulture)),
        E("natOp", "DEVOLUCAO DE VENDA"),
        E("mod", Model),
        E("serie", r.Series),
        E("nNF", r.Number),
        E("dhEmi", r.IssuedAt.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)),
        E("tpNF", 0),          // entry: the goods come back in
        E("idDest", 1),
        E("cMunFG", r.Emitter.Address.CityCode),
        E("tpImp", 1),         // DANFE, portrait
        E("tpEmis", (int)EmissionMode.Normal),
        E("cDV", key.Digit),
        E("tpAmb", r.Environment),
        E("finNFe", 4),        // devolução
        E("indFinal", 1),
        E("indPres", 1),
        E("procEmi", 0),
        E("verProc", NfceXmlBuilder.ApplicationVersion),
        new XElement(Ns + "NFref", E("refNFe", original.Value)));

    private static XElement Dest(ReturnConsumer c) => new(Ns + "dest",
        E("CPF", c.Cpf),
        E("xNome", c.Name),
        new XElement(Ns + "enderDest",
            E("xLgr", c.Address.Street),
            E("nro", c.Address.Number),
            E("xBairro", c.Address.District),
            E("cMun", c.Address.CityCode),
            E("xMun", c.Address.City),
            E("UF", c.Address.State),
            E("CEP", c.Address.ZipCode),
            E("cPais", 1058),
            E("xPais", "Brasil")),
        E("indIEDest", 9));    // consumer, not a taxpayer

    private static XElement Det(int number, ReturnedNfceItem item, Dictionary<int, XElement> originals)
    {
        if (!originals.TryGetValue(item.OriginalItem, out var source))
        {
            throw new ArgumentException($"Item {item.OriginalItem} is not on the original NFC-e.", nameof(item));
        }

        var det = new XElement(source);
        det.SetAttributeValue("nItem", number);
        var prod = det.Element(Ns + "prod")!;
        var sold = Decimal(prod, "qCom");
        if (item.Quantity <= 0m || item.Quantity > sold)
        {
            throw new ArgumentException($"Item {item.OriginalItem}: {item.Quantity} returned of {sold} sold.", nameof(item));
        }

        var share = item.Quantity / sold;
        var cfop = (string)prod.Element(Ns + "CFOP")!;
        prod.SetElementValue(Ns + "CFOP", ReturnCfop.TryGetValue(cfop, out var back)
            ? back
            : throw new InvalidOperationException($"No return CFOP mapped for sale CFOP {cfop}; the tax team must add it."));
        prod.SetElementValue(Ns + "qCom", Qty(item.Quantity));
        prod.SetElementValue(Ns + "qTrib", Qty(item.Quantity));
        prod.SetElementValue(Ns + "vProd", Money(share == 1m ? Decimal(prod, "vProd") : Decimal(prod, "vUnCom") * item.Quantity));
        if (prod.Element(Ns + "vDesc") is { } desc) desc.Value = Money(decimal.Parse(desc.Value, CultureInfo.InvariantCulture) * share);

        var imposto = det.Element(Ns + "imposto")!;
        foreach (var field in imposto.Descendants().Where(e => Scaled.Contains(e.Name.LocalName) && !e.HasElements))
        {
            field.Value = Money(decimal.Parse(field.Value, CultureInfo.InvariantCulture) * share);
        }

        foreach (var group in imposto.Descendants().Where(e => e.HasElements).Append(imposto))
        {
            foreach (var (rate, value, bases) in Recomputed)
            {
                if (group.Element(Ns + rate) is not { } r || group.Element(Ns + value) is not { } v) continue;
                var groupBase = bases
                    .Select(name => group.Element(Ns + name) ?? group.Ancestors().Select(a => a.Element(Ns + name)).FirstOrDefault(b => b is not null))
                    .FirstOrDefault(b => b is not null);
                if (groupBase is null) continue;
                v.Value = Money(decimal.Parse(groupBase.Value, CultureInfo.InvariantCulture) * decimal.Parse(r.Value, CultureInfo.InvariantCulture) / 100m);
            }
        }

        if (imposto.Descendants(Ns + "gIBSCBS").FirstOrDefault() is { } gIbsCbs && gIbsCbs.Element(Ns + "vIBS") is { } vIbs)
        {
            vIbs.Value = Money(Sum(gIbsCbs, "vIBSUF") + Sum(gIbsCbs, "vIBSMun"));
        }

        // How much of the original item came back (pDevol), after the taxes and before any infAdProd.
        imposto.AddAfterSelf(new XElement(Ns + "impostoDevol",
            E("pDevol", (share * 100m).ToString("0.00", CultureInfo.InvariantCulture)),
            new XElement(Ns + "IPI", E("vIPIDevol", Money(0m)))));
        return det;
    }

    private static XElement Total(IReadOnlyList<XElement> dets)
    {
        decimal All(string name) => dets.Sum(d => d.Descendants(Ns + name).Sum(e => decimal.Parse(e.Value, CultureInfo.InvariantCulture)));
        decimal Icms(string name) => dets.Sum(d => d.Element(Ns + "imposto")!.Element(Ns + "ICMS")?.Descendants(Ns + name)
            .Sum(e => decimal.Parse(e.Value, CultureInfo.InvariantCulture)) ?? 0m);

        var products = All("vProd");
        var discounts = dets.Sum(d => d.Element(Ns + "prod")!.Elements(Ns + "vDesc").Sum(e => decimal.Parse(e.Value, CultureInfo.InvariantCulture)));
        var approximate = dets.Sum(d => d.Element(Ns + "imposto")!.Elements(Ns + "vTotTrib").Sum(e => decimal.Parse(e.Value, CultureInfo.InvariantCulture)));
        var hasIbsCbs = dets.Any(d => d.Descendants(Ns + "IBSCBS").Any());

        return new XElement(Ns + "total",
            new XElement(Ns + "ICMSTot",
                E("vBC", Money(Icms("vBC"))),
                E("vICMS", Money(Icms("vICMS"))),
                E("vICMSDeson", Money(0m)),
                E("vFCP", Money(Icms("vFCP"))),
                E("vBCST", Money(0m)),
                E("vST", Money(0m)),
                E("vFCPST", Money(0m)),
                E("vFCPSTRet", Money(0m)),
                E("vProd", Money(products)),
                E("vFrete", Money(0m)),
                E("vSeg", Money(0m)),
                E("vDesc", Money(discounts)),
                E("vII", Money(0m)),
                E("vIPI", Money(0m)),
                E("vIPIDevol", Money(0m)),
                E("vPIS", Money(All("vPIS"))),
                E("vCOFINS", Money(All("vCOFINS"))),
                E("vOutro", Money(0m)),
                E("vNF", Money(products - discounts)),
                approximate > 0m ? E("vTotTrib", Money(approximate)) : null),
            hasIbsCbs
                ? new XElement(Ns + "IBSCBSTot",
                    E("vBCIBSCBS", Money(dets.Sum(d => d.Descendants(Ns + "gIBSCBS").Elements(Ns + "vBC").Sum(e => decimal.Parse(e.Value, CultureInfo.InvariantCulture))))),
                    new XElement(Ns + "gIBS", E("vIBS", Money(All("vIBS")))),
                    new XElement(Ns + "gCBS", E("vCBS", Money(All("vCBS")))))
                : null);
    }

    private static decimal Sum(XElement scope, string name) =>
        scope.Descendants(Ns + name).Sum(e => decimal.Parse(e.Value, CultureInfo.InvariantCulture));

    private static decimal Decimal(XElement parent, string name) => decimal.Parse((string)parent.Element(Ns + name)!, CultureInfo.InvariantCulture);

    private static XElement E(string name, object value) => new(Ns + name, value);

    private static string Money(decimal v) => decimal.Round(v, 2, MidpointRounding.ToEven).ToString("0.00", CultureInfo.InvariantCulture);

    private static string Qty(decimal v) => v.ToString("0.0000", CultureInfo.InvariantCulture);
}
