using System.Globalization;
using System.Xml.Linq;
using RetailFlow.Fiscal.Nfce;

namespace RetailFlow.Fiscal.Danfe;

public sealed record DanfeParty(string Document, string Name, string? StateRegistration, string? Address);

public sealed record DanfeItem(int Number, string Code, string Description, string Ncm, string Cfop, string Unit,
    decimal Quantity, decimal UnitPrice, decimal Total, decimal Discount);

public sealed record DanfeTotals(decimal Products, decimal Discount, decimal Total, decimal Icms, decimal IcmsSt,
    decimal Pis, decimal Cofins, decimal ApproximateTaxes, decimal? Ibs, decimal? Cbs);

public sealed record DanfePayment(string Code, string Description, decimal Amount);

/// <summary>
/// What a DANFE shows, read from the XML itself - never from the sale or the index, so the
/// preview is exactly the document SEFAZ holds. Works on the bare NFe and on nfeProc (with
/// the authorisation protocol).
/// </summary>
public sealed record DanfeView(
    int Model, string AccessKey, int Series, long Number, DateTimeOffset IssuedAt, int Environment, int EmissionType,
    string NatureOfOperation, DanfeParty Emitter, DanfeParty? Recipient,
    IReadOnlyList<DanfeItem> Items, DanfeTotals Totals, IReadOnlyList<DanfePayment> Payments, decimal Change,
    string? Protocol, DateTimeOffset? AuthorizedAt, string? QrCode, string? ConsultationUrl,
    IReadOnlyList<string> References, string? AdditionalInfo)
{
    private static readonly XNamespace Ns = NfceXmlBuilder.Ns;

    public bool IsHomologation => Environment == NfceDocument.Homologation;

    /// <summary>Tipo de emissão 9 (NFC-e offline) / 5 (FS-DA) etc.: anything but 1 is a contingency.</summary>
    public bool IssuedInContingency => EmissionType != 1;

    /// <summary>The key in groups of four, as printed.</summary>
    public string FormattedKey => string.Join(' ', Enumerable.Range(0, AccessKey.Length / 4).Select(i => AccessKey.Substring(i * 4, 4)));

    public static DanfeView Read(XDocument xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        var inf = xml.Descendants(Ns + "infNFe").FirstOrDefault()
            ?? throw new FormatException("Not an NF-e/NFC-e: there is no infNFe.");
        var ide = Required(inf, "ide");
        var emit = Required(inf, "emit");
        var dest = inf.Element(Ns + "dest");
        var total = Required(inf, "total").Element(Ns + "ICMSTot") ?? throw new FormatException("The document has no ICMSTot.");
        var ibsCbs = inf.Element(Ns + "total")!.Element(Ns + "IBSCBSTot");
        var prot = xml.Descendants(Ns + "infProt").FirstOrDefault();
        var supl = xml.Descendants(Ns + "infNFeSupl").FirstOrDefault();
        var pag = inf.Element(Ns + "pag");

        return new DanfeView(
            Model: Int(ide, "mod"),
            AccessKey: inf.Attribute("Id")?.Value is { Length: 47 } id ? id[3..] : throw new FormatException("infNFe has no valid Id."),
            Series: Int(ide, "serie"),
            Number: long.Parse(Text(ide, "nNF")!, CultureInfo.InvariantCulture),
            IssuedAt: DateTimeOffset.Parse(Text(ide, "dhEmi")!, CultureInfo.InvariantCulture),
            Environment: Int(ide, "tpAmb"),
            EmissionType: Int(ide, "tpEmis"),
            NatureOfOperation: Text(ide, "natOp") ?? string.Empty,
            Emitter: Party(emit, "enderEmit")!,
            Recipient: dest is null ? null : Party(dest, "enderDest"),
            Items: inf.Elements(Ns + "det").Select(det =>
            {
                var prod = Required(det, "prod");
                return new DanfeItem(
                    int.Parse(det.Attribute("nItem")!.Value, CultureInfo.InvariantCulture),
                    Text(prod, "cProd") ?? string.Empty, Text(prod, "xProd") ?? string.Empty,
                    Text(prod, "NCM") ?? string.Empty, Text(prod, "CFOP") ?? string.Empty, Text(prod, "uCom") ?? string.Empty,
                    Dec(prod, "qCom"), Dec(prod, "vUnCom"), Dec(prod, "vProd"), Dec(prod, "vDesc"));
            }).ToList(),
            Totals: new DanfeTotals(
                Dec(total, "vProd"), Dec(total, "vDesc"), Dec(total, "vNF"), Dec(total, "vICMS"), Dec(total, "vST"),
                Dec(total, "vPIS"), Dec(total, "vCOFINS"), Dec(total, "vTotTrib"),
                ibsCbs?.Element(Ns + "gIBS") is { } gIbs ? Dec(gIbs, "vIBS") : null,
                ibsCbs?.Element(Ns + "gCBS") is { } gCbs ? Dec(gCbs, "vCBS") : null),
            Payments: pag is null ? [] : pag.Elements(Ns + "detPag")
                .Select(p => new DanfePayment(Text(p, "tPag") ?? "99", PaymentName(Text(p, "tPag")), Dec(p, "vPag"))).ToList(),
            Change: pag is null ? 0m : Dec(pag, "vTroco"),
            Protocol: prot is null ? null : Text(prot, "nProt"),
            AuthorizedAt: prot is not null && Text(prot, "dhRecbto") is { } at ? DateTimeOffset.Parse(at, CultureInfo.InvariantCulture) : null,
            QrCode: supl is null ? null : Text(supl, "qrCode"),
            ConsultationUrl: supl is null ? null : Text(supl, "urlChave"),
            References: ide.Elements(Ns + "NFref").Select(r => r.Element(Ns + "refNFe")?.Value).OfType<string>().ToList(),
            AdditionalInfo: inf.Element(Ns + "infAdic") is { } adic ? Text(adic, "infCpl") : null);
    }

    /// <summary>Meio de pagamento (tPag) as the consumer reads it.</summary>
    public static string PaymentName(string? code) => code switch
    {
        "01" => "Dinheiro",
        "02" => "Cheque",
        "03" => "Cartão de crédito",
        "04" => "Cartão de débito",
        "05" => "Crédito loja",
        "10" => "Vale alimentação",
        "11" => "Vale refeição",
        "12" => "Vale presente",
        "13" => "Vale combustível",
        "15" => "Boleto",
        "16" => "Depósito",
        "17" => "PIX",
        "18" => "Transferência",
        "19" => "Fidelidade / cashback",
        "90" => "Sem pagamento",
        _ => "Outros",
    };

    private static DanfeParty? Party(XElement scope, string addressElement)
    {
        var document = Text(scope, "CNPJ") ?? Text(scope, "CPF") ?? Text(scope, "idEstrangeiro");
        var address = scope.Element(Ns + addressElement) is { } a
            ? string.Join(", ", new[] { Text(a, "xLgr"), Text(a, "nro"), Text(a, "xBairro"), Text(a, "xMun") + (Text(a, "UF") is { } uf ? "/" + uf : null) }
                .Where(s => !string.IsNullOrWhiteSpace(s)))
            : null;
        return new DanfeParty(document ?? string.Empty, Text(scope, "xNome") ?? string.Empty, Text(scope, "IE"), address);
    }

    private static XElement Required(XElement scope, string name) =>
        scope.Element(Ns + name) ?? throw new FormatException($"The document has no {name}.");

    private static string? Text(XElement scope, string name) => scope.Element(Ns + name)?.Value;

    private static int Int(XElement scope, string name) => int.Parse(Text(scope, name) ?? "0", CultureInfo.InvariantCulture);

    private static decimal Dec(XElement scope, string name) =>
        Text(scope, name) is { } v ? decimal.Parse(v, CultureInfo.InvariantCulture) : 0m;
}
