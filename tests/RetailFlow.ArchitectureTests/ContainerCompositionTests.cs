using System.Xml.Linq;

namespace RetailFlow.ArchitectureTests;

/// <summary>
/// The C4 container view as executable checks: which deployable composes which modules.
/// Read from the host project files, because a host's composition is decided by its
/// project references - an assembly-level check would miss a reference nobody uses yet.
/// </summary>
public class ContainerCompositionTests
{
    /// <summary>
    /// Every deployable in the container view, with exactly the modules it hosts.
    /// A module missing here, or one too many, is a drift from the drawing.
    /// </summary>
    private static readonly Dictionary<string, string[]> HostedModules = new()
    {
        // "venda, devolução, caixa, pagamentos, réplicas de catálogo e de clientes, e dispositivos"
        ["RetailFlow.Api"] =
        [
            "RetailFlow.Sales", "RetailFlow.Returns", "RetailFlow.Cashier", "RetailFlow.Cashier.Persistence",
            "RetailFlow.Payments", "RetailFlow.StoreCatalog", "RetailFlow.StockLedger", "RetailFlow.DeviceManagement",
            "RetailFlow.Sales.Persistence", "RetailFlow.Payments.Persistence", "RetailFlow.StockLedger.Persistence", "RetailFlow.StoreCatalog.Persistence",
            "RetailFlow.Returns.Persistence",
            "RetailFlow.Customers", "RetailFlow.Customers.Persistence", // the customer replica, one lookup at a time (ADR-0027)
        ],
        ["RetailFlow.Fiscal.Host"] = ["RetailFlow.Fiscal"],
        ["RetailFlow.Workers"] = ["RetailFlow.Sales", "RetailFlow.StockLedger"],
        ["RetailFlow.ErpConnector"] = ["RetailFlow.ErpIntegration"],
        ["RetailFlow.StoreEdge"] =
        [
            "RetailFlow.Sales", "RetailFlow.Cashier", "RetailFlow.Payments", "RetailFlow.StoreCatalog", "RetailFlow.Fiscal",
            "RetailFlow.Returns", // the return at the counter, offline too (ADR-0005, ADR-0017)
            "RetailFlow.DeviceManagement", // the device half of enrollment and updates (ADR-0025/0026)
        ],
        ["RetailFlow.OutboxRelay"] = [],
        ["RetailFlow.Gateway"] = [],
        ["RetailFlow.Admin"] = [],
    };

    [Fact]
    public void EveryContainerInTheDrawing_HasAHost()
    {
        var hosts = Directory.GetFiles(Path.Combine(RepoRoot, "src", "Hosts"), "*.csproj", SearchOption.AllDirectories)
            .Select(Path.GetFileNameWithoutExtension)
            .Order()
            .ToArray();

        Assert.Equal(HostedModules.Keys.Order().ToArray(), hosts);
    }

    [Fact]
    public void EachHost_ComposesExactlyTheModulesTheDrawingGivesIt()
    {
        foreach (var (host, expected) in HostedModules)
        {
            var actual = ModuleReferencesOf(host);
            Assert.True(
                expected.Order().SequenceEqual(actual.Order()),
                $"{host}: expected [{string.Join(", ", expected)}], found [{string.Join(", ", actual)}]");
        }
    }

    [Fact]
    public void OnlyTheFiscalContainer_IssuesInTheCloud()
    {
        // NFC-e is issued at the store (Store Edge); everything fiscal in the cloud is the
        // Fiscal container's. The Api loading the module would put SEFAZ latency and rate
        // limits back on the till's synchronous path.
        var cloudHostsWithFiscal = HostedModules.Keys
            .Where(h => h != "RetailFlow.StoreEdge" && ModuleReferencesOf(h).Contains("RetailFlow.Fiscal"))
            .ToArray();

        Assert.Equal(["RetailFlow.Fiscal.Host"], cloudHostsWithFiscal);
    }

    private static string[] ModuleReferencesOf(string host)
    {
        var project = Directory.GetFiles(Path.Combine(RepoRoot, "src", "Hosts"), host + ".csproj", SearchOption.AllDirectories).Single();
        return XDocument.Load(project)
            .Descendants("ProjectReference")
            .Select(r => r.Attribute("Include")!.Value.Replace('\\', '/'))
            .Where(path => path.Contains("/Modules/", StringComparison.Ordinal))
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .ToArray();
    }

    private static string RepoRoot { get; } = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RetailFlow.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("RetailFlow.slnx not found above the test output.");
    }
}
