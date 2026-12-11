using System.Text;
using RetailFlow.Coordination.Partitioning;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Peripherals;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.UnitTests.StoreEdge;

public sealed class PeripheralsAndTerminalTests : IAsyncLifetime
{
    private static readonly DeviceId Edge = DeviceId.From(Guid.CreateVersion7());
    private static readonly DeviceId Terminal = DeviceId.From(Guid.CreateVersion7());
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rf-edge-pt-{Guid.NewGuid():N}.db");
    private LocalDatabase _db = null!;

    public async Task InitializeAsync()
    {
        _db = EdgeTestDatabase.Create(_file);
        await _db.EnsureCreatedAsync();
    }

    public Task DisposeAsync()
    {
        EdgeTestDatabase.Delete(_db, _file);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AnEmergencyTerminal_GetsTheTopOfTheRange_AndTheTwoNeverOverlap()
    {
        var edge = new NumberRangeStore(_db, Edge);
        await edge.SaveLeaseAsync(NumberRange.Lease(Edge, 65, 1, 1, 1000));
        await edge.TakeAsync(65, 1); // 1 already used

        var ceded = await edge.CedeToTerminalAsync(Terminal, 65, 1, 50);

        Assert.Equal((951L, 1000L), (ceded!.Start, ceded.End));
        Assert.Equal(949, await edge.RemainingAsync(65, 1)); // 2..950

        var terminal = new NumberRangeStore(_db, Terminal);
        Assert.Equal(951, await terminal.TakeAsync(65, 1));

        var edgeNumbers = new List<long>();
        while (await edge.TakeAsync(65, 1) is { } n) edgeNumbers.Add(n);
        Assert.Equal(950, edgeNumbers.Max()); // the edge stops where the terminal begins
    }

    [Fact]
    public async Task TheEdgeKeepsAtLeastOneNumber_WhenCeding()
    {
        var edge = new NumberRangeStore(_db, Edge);
        await edge.SaveLeaseAsync(NumberRange.Lease(Edge, 65, 2, 1, 10));

        Assert.Null(await edge.CedeToTerminalAsync(Terminal, 65, 2, 10));
        Assert.NotNull(await edge.CedeToTerminalAsync(Terminal, 65, 2, 9));
    }

    private static DanfeReceipt Receipt(bool contingency) => new(
        "LOJA DEMO LTDA", "12345678000195", "Rua A, 100 - Centro - Sao Paulo/SP",
        [new DanfeLine(1, "7891000100103", "CAFE 500G", 1, "UN", 12.90m, 12.90m)],
        12.90m, 0m, 12.90m, [("Dinheiro", 20m)], 7.10m,
        "35261112345678000195650010000014571123456781", 1457, 1, new DateTimeOffset(2026, 11, 15, 10, 30, 0, TimeSpan.FromHours(-3)),
        contingency ? null : "135260000000001", contingency, "https://nfce.example/qrcode?p=abc|2|2|1|HASH", "https://nfce.example/consulta", 4.06m);

    [Fact]
    public void TheDanfe_CarriesTheKeyInGroupsOfFour_AndTheQrCode()
    {
        var bytes = EscPosDanfe.Render(Receipt(contingency: false));
        var text = Encoding.Latin1.GetString(bytes);

        Assert.Contains("3526 1112 3456 7800 0195 6500 1000 0014 5711 2345 6781", text, StringComparison.Ordinal);
        Assert.Contains("Protocolo de autorizacao 135260000000001", text, StringComparison.Ordinal);
        Assert.Contains("https://nfce.example/qrcode?p=abc|2|2|1|HASH", text, StringComparison.Ordinal);
        Assert.Contains("CNPJ 12.345.678/0001-95", text, StringComparison.Ordinal);
        Assert.Equal([0x1D, 0x56, 0x42, 0x00], bytes[^4..]); // cut
    }

    [Fact]
    public void AContingencyDanfe_SaysSo_AndHasNoProtocol()
    {
        var text = Encoding.Latin1.GetString(EscPosDanfe.Render(Receipt(contingency: true)));

        Assert.Contains("EMITIDA EM CONTINGENCIA", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Protocolo", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TheQrCodeCommand_StoresExactlyTheData()
    {
        var qr = EscPosDanfe.QrCode("ABC");

        // store block: GS ( k pL pH 31 50 30 data, with pL = len + 3
        var store = qr.AsSpan(25, 8 + 3).ToArray();
        Assert.Equal(new byte[] { 0x1D, 0x28, 0x6B, 6, 0, 0x31, 0x50, 0x30, (byte)'A', (byte)'B', (byte)'C' }, store);
    }

    [Fact]
    public async Task TheNetworkPrinter_SendsTheBytesAsTheyAre_OverRawTcp()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var received = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var copy = new MemoryStream();
            await client.GetStream().CopyToAsync(copy);
            return copy.ToArray();
        });
        var printer = new NetworkReceiptPrinter(new PrinterSettings { Address = $"127.0.0.1:{port}" });

        await printer.PrintAsync(EscPosDanfe.OpenDrawer);

        Assert.Equal(EscPosDanfe.OpenDrawer, await received.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void TheDrawer_OpensWithEscP() => Assert.Equal(new byte[] { 0x1B, 0x70, 0x00, 0x19, 0xFA }, EscPosDanfe.OpenDrawer);
}
