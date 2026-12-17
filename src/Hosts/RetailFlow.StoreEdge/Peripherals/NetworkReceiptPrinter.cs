using System.Globalization;
using System.Net.Sockets;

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
