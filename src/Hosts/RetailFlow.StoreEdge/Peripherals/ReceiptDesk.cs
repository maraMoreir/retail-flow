using System.Globalization;
using System.Net.Sockets;
using System.Text.Json;
using System.Xml.Linq;
using QRCoder;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.LocalApi;
using RetailFlow.StoreEdge.Sales;

namespace RetailFlow.StoreEdge.Peripherals;

/// <summary>The store's thermal printer, as the Edge reaches it. Empty address: no printer, the till prints through the browser.</summary>
public sealed class PrinterSettings
{
    public const string SectionName = "Printer";

    /// <summary><c>host:port</c> of an ESC/POS printer on the store network (raw TCP, usually port 9100).</summary>
    public string Address { get; init; } = string.Empty;

    public int TimeoutSeconds { get; init; } = 5;
}

/// <summary>Raw TCP ("JetDirect", port 9100): what most network thermal printers speak.</summary>
internal sealed class NetworkReceiptPrinter(PrinterSettings settings) : IReceiptPrinter
{
    public async Task PrintAsync(ReadOnlyMemory<byte> escPos, CancellationToken cancellationToken = default)
    {
        var separator = settings.Address.LastIndexOf(':');
        var (host, port) = separator > 0
            ? (settings.Address[..separator], int.Parse(settings.Address[(separator + 1)..], CultureInfo.InvariantCulture))
            : (settings.Address, 9100);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, timeout.Token);
        await using var stream = client.GetStream();
        await stream.WriteAsync(escPos, timeout.Token);
        await stream.FlushAsync(timeout.Token);
    }
}

/// <summary>
/// The consumer's receipt of a sale already issued (Fase 9): printed on the store's thermal
/// printer, or its QR Code drawn for the browser receipt. Everything on it comes from the
/// signed NFC-e - items, totals, payments, CPF - so the paper says exactly what went to
/// SEFAZ; the QR Code and the lookup URL come from the answer the till got.
/// </summary>
internal sealed class ReceiptDesk(EdgeSales sales, EdgeFiscalDocuments documents, IReceiptPrinter? printer = null)
{
    private static readonly XNamespace Ns = "http://www.portalfiscal.inf.br/nfe";

    public async Task<IResult> PrintAsync(Guid saleId, bool openDrawer, CancellationToken cancellationToken)
    {
        if (printer is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "printer.not_configured",
                detail: "This store has no thermal printer configured; print from the browser.");
        }

        var receipt = await ReceiptAsync(saleId, cancellationToken);
        if (receipt is null) return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "sales.not_found");

        var bytes = EscPosDanfe.Render(receipt);
        if (openDrawer) bytes = [.. EscPosDanfe.OpenDrawer, .. bytes];
        try
        {
            await printer.PrintAsync(bytes, cancellationToken);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "printer.unreachable", detail: ex.Message);
        }

        return Results.NoContent();
    }

    public async Task<IResult> QrCodeAsync(Guid saleId, CancellationToken cancellationToken)
    {
        var answer = await AnswerAsync(saleId, cancellationToken);
        if (answer is null) return Results.NotFound();

        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(answer.QrCode, QRCodeGenerator.ECCLevel.M);
        return Results.Content(new SvgQRCode(data).GetGraphic(4), "image/svg+xml");
    }

    public async Task<DanfeReceipt?> ReceiptAsync(Guid saleId, CancellationToken cancellationToken = default)
    {
        var answer = await AnswerAsync(saleId, cancellationToken);
        if (answer is null) return null;

        var document = (await documents.OfSaleAsync(saleId, cancellationToken)).LastOrDefault(d => d.Key.Value == answer.AccessKey);
        if (document is null) return null;
        return FromNfce(document.SignedXml, document.Protocol, answer);
    }

    private async Task<CheckoutResponse?> AnswerAsync(Guid saleId, CancellationToken cancellationToken)
    {
        var json = await sales.ResponseOfAsync(saleId, cancellationToken);
        if (json is null) return null;

        // An exchange stores its whole answer; the receipt is the sale's.
        using var parsed = JsonDocument.Parse(json);
        var sale = parsed.RootElement.TryGetProperty("sale", out var inner) ? inner : parsed.RootElement;
        return sale.Deserialize<CheckoutResponse>(JsonSerializerOptions.Web);
    }

    internal static DanfeReceipt FromNfce(string signedXml, string? protocol, CheckoutResponse answer)
    {
        var inf = XDocument.Parse(signedXml).Descendants(Ns + "infNFe").Single();
        string Text(XElement parent, string name) => parent.Element(Ns + name)?.Value ?? string.Empty;
        decimal Number(XElement? parent, string name) =>
            parent?.Element(Ns + name) is { } e ? decimal.Parse(e.Value, CultureInfo.InvariantCulture) : 0m;

        var ide = inf.Element(Ns + "ide")!;
        var emit = inf.Element(Ns + "emit")!;
        var address = emit.Element(Ns + "enderEmit")!;
        var total = inf.Element(Ns + "total")!.Element(Ns + "ICMSTot");
        var pag = inf.Element(Ns + "pag")!;

        var lines = inf.Elements(Ns + "det").Select(det =>
        {
            var prod = det.Element(Ns + "prod")!;
            return new DanfeLine(int.Parse(det.Attribute("nItem")!.Value, CultureInfo.InvariantCulture), Text(prod, "cProd"), Text(prod, "xProd"),
                Number(prod, "qCom"), Text(prod, "uCom"), Number(prod, "vUnCom"), Number(prod, "vProd"));
        }).ToList();

        return new DanfeReceipt(
            Text(emit, "xNome"),
            Text(emit, "CNPJ"),
            $"{Text(address, "xLgr")}, {Text(address, "nro")} - {Text(address, "xBairro")} - {Text(address, "xMun")}/{Text(address, "UF")}",
            lines,
            Number(total, "vProd"),
            Number(total, "vDesc"),
            Number(total, "vNF"),
            [.. pag.Elements(Ns + "detPag").Select(p => (Tender(Text(p, "tPag")), Number(p, "vPag")))],
            Number(pag, "vTroco"),
            answer.AccessKey,
            long.Parse(Text(ide, "nNF"), CultureInfo.InvariantCulture),
            int.Parse(Text(ide, "serie"), CultureInfo.InvariantCulture),
            DateTimeOffset.Parse(Text(ide, "dhEmi"), CultureInfo.InvariantCulture),
            protocol,
            Text(ide, "tpEmis") == ((int)EmissionMode.OfflineContingency).ToString(CultureInfo.InvariantCulture),
            answer.QrCode,
            answer.ConsultationUrl,
            Number(total, "vTotTrib"),
            inf.Element(Ns + "dest")?.Element(Ns + "CPF")?.Value);
    }

    private static string Tender(string tPag) => tPag switch
    {
        "01" => "Dinheiro",
        "03" => "Cartao de Credito",
        "04" => "Cartao de Debito",
        "05" => "Credito Loja",
        "10" => "Vale Alimentacao",
        "17" => "PIX",
        _ => "Outros",
    };
}
