using System.Globalization;
using System.Text;

namespace RetailFlow.StoreEdge.Peripherals;

/// <summary>What goes on the consumer's receipt.</summary>
public sealed record DanfeLine(int Number, string Code, string Description, decimal Quantity, string Unit, decimal UnitPrice, decimal Total);

public sealed record DanfeReceipt(
    string EmitterName,
    string Cnpj,
    string Address,
    IReadOnlyList<DanfeLine> Lines,
    decimal Products,
    decimal Discount,
    decimal Total,
    IReadOnlyList<(string Method, decimal Amount)> Payments,
    decimal Change,
    string AccessKey,
    long Number,
    int Series,
    DateTimeOffset IssuedAt,
    string? Protocol,
    bool Contingency,
    string QrCode,
    string ConsultationUrl,
    decimal ApproximateTaxes,
    string? ConsumerCpf = null);

/// <summary>
/// The DANFE NFC-e as ESC/POS bytes for an 80 mm thermal printer (48 columns). Built as
/// bytes, not sent: the printer driver behind <see cref="IReceiptPrinter"/> owns the port,
/// so this stays testable and printer-agnostic within the ESC/POS family.
///
/// The QR Code is printed by the printer itself (GS ( k, model 2), so the URL and its hash
/// go out exactly as the emitter computed them. In contingency the receipt says so, as
/// the layout requires, because the consumer cannot look it up yet.
/// </summary>
public static class EscPosDanfe
{
    public const int Columns = 48;

    private static readonly byte[] Init = [0x1B, 0x40];
    private static readonly byte[] CodePage860 = [0x1B, 0x74, 0x03]; // Portuguese
    private static readonly byte[] AlignLeft = [0x1B, 0x61, 0x00];
    private static readonly byte[] AlignCenter = [0x1B, 0x61, 0x01];
    private static readonly byte[] BoldOn = [0x1B, 0x45, 0x01];
    private static readonly byte[] BoldOff = [0x1B, 0x45, 0x00];
    private static readonly byte[] Cut = [0x1D, 0x56, 0x42, 0x00];

    /// <summary>ESC p: pulse on pin 2, the drawer most printers drive.</summary>
    public static readonly byte[] OpenDrawer = [0x1B, 0x70, 0x00, 0x19, 0xFA];

    private static readonly Encoding Text = CreateEncoding();

    public static byte[] Render(DanfeReceipt r)
    {
        ArgumentNullException.ThrowIfNull(r);
        using var output = new MemoryStream();
        void Raw(byte[] bytes) => output.Write(bytes);
        void Line(string text = "") => output.Write(Text.GetBytes(text + "\n"));

        Raw(Init);
        Raw(CodePage860);
        Raw(AlignCenter);
        Raw(BoldOn);
        Line(Fit(r.EmitterName));
        Raw(BoldOff);
        Line($"CNPJ {FormatCnpj(r.Cnpj)}");
        Line(Fit(r.Address));
        Line("DANFE NFC-e - Documento Auxiliar");
        Line("da Nota Fiscal de Consumidor Eletronica");
        Line(new string('-', Columns));

        Raw(AlignLeft);
        foreach (var l in r.Lines)
        {
            Line(Fit($"{l.Number:000} {l.Code} {l.Description}"));
            Line(Right($"{Qty(l.Quantity)} {l.Unit} x {Money(l.UnitPrice)}", Money(l.Total)));
        }

        Line(new string('-', Columns));
        Line(Right("Qtde. total de itens", r.Lines.Count.ToString(CultureInfo.InvariantCulture)));
        Line(Right("Valor total R$", Money(r.Products)));
        if (r.Discount > 0m) Line(Right("Descontos R$", Money(r.Discount)));
        Raw(BoldOn);
        Line(Right("Valor a pagar R$", Money(r.Total)));
        Raw(BoldOff);
        foreach (var (method, amount) in r.Payments) Line(Right(method, Money(amount)));
        if (r.Change > 0m) Line(Right("Troco R$", Money(r.Change)));
        Line(Fit($"Tributos aprox. R$ {Money(r.ApproximateTaxes)} (Lei 12.741/2012)"));

        Raw(AlignCenter);
        Line(new string('-', Columns));
        if (r.Contingency)
        {
            Raw(BoldOn);
            Line("EMITIDA EM CONTINGENCIA");
            Line("Pendente de autorizacao");
            Raw(BoldOff);
        }

        Line($"NFC-e n {r.Number:000000000} Serie {r.Series:000}");
        Line(r.IssuedAt.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture));
        Line("Consulte pela chave de acesso em");
        Line(Fit(r.ConsultationUrl));
        Line(GroupKey(r.AccessKey));
        Line(r.ConsumerCpf is null ? "CONSUMIDOR NAO IDENTIFICADO" : $"CONSUMIDOR CPF {r.ConsumerCpf}");
        if (r.Protocol is not null) Line($"Protocolo de autorizacao {r.Protocol}");

        Raw(QrCode(r.QrCode));
        Line();
        Raw(Cut);
        return output.ToArray();
    }

    /// <summary>GS ( k, model 2: select model, module size, error correction M, store data, print.</summary>
    public static byte[] QrCode(string data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var payload = Encoding.ASCII.GetBytes(data);
        var length = payload.Length + 3;
        byte pL = (byte)(length % 256), pH = (byte)(length / 256);
        return
        [
            0x1D, 0x28, 0x6B, 0x04, 0x00, 0x31, 0x41, 0x32, 0x00, // model 2
            0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x43, 0x05,       // module size 5
            0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x45, 0x31,       // error correction M
            0x1D, 0x28, 0x6B, pL, pH, 0x31, 0x50, 0x30, .. payload, // store
            0x1D, 0x28, 0x6B, 0x03, 0x00, 0x31, 0x51, 0x30,       // print
        ];
    }

    /// <summary>The 44 digits in groups of four, as the consumer types them.</summary>
    public static string GroupKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return string.Join(' ', Enumerable.Range(0, (key.Length + 3) / 4).Select(i => key.Substring(i * 4, Math.Min(4, key.Length - (i * 4)))));
    }

    private static string FormatCnpj(string c) =>
        c.Length == 14 ? $"{c[..2]}.{c[2..5]}.{c[5..8]}/{c[8..12]}-{c[12..]}" : c;

    private static string Fit(string text) => text.Length <= Columns ? text : text[..Columns];

    private static string Right(string left, string right)
    {
        var room = Columns - right.Length - 1;
        var l = left.Length > room ? left[..room] : left;
        return l + new string(' ', Columns - l.Length - right.Length) + right;
    }

    private static string Money(decimal v) => v.ToString("#,##0.00", CultureInfo.GetCultureInfo("pt-BR"));

    private static string Qty(decimal v) => v.ToString("0.###", CultureInfo.GetCultureInfo("pt-BR"));

    private static Encoding CreateEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(860);
    }
}
