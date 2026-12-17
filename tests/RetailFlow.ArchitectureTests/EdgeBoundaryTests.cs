using System.Reflection;
using System.Text.RegularExpressions;
using NetArchTest.Rules;

namespace RetailFlow.ArchitectureTests;

/// <summary>
/// ADR-0029 as executable checks: the Store Edge is a modular monolith on one SQLite file,
/// and its components keep to themselves - by namespace, and by table prefix, which is
/// the version of "a schema per module" SQLite allows.
/// </summary>
public partial class EdgeBoundaryTests
{
    private static readonly Assembly Edge = Assembly.Load("RetailFlow.StoreEdge");
    private const string Root = "RetailFlow.StoreEdge.";

    /// <summary>
    /// The graph from ADR-0029, plus the one edge the C4 draws on top of it: the Cloud Sync
    /// Worker leases numbers into the Number Range Store (sync → Fiscal). LocalApi is the
    /// composition root and may see everything; Storage is infrastructure and sees nothing.
    /// </summary>
    private static readonly Dictionary<string, string[]> Allowed = new()
    {
        ["Sales"] = ["Catalog", "Cashier", "Outbox", "Storage"],
        ["Cashier"] = ["Outbox", "Storage"],
        ["Returns"] = ["Storage"],
        ["Customers"] = ["Storage"], // the customer cache: filled by LocalApi from the cloud, purged by age (ADR-0027)
        ["Fiscal"] = ["Outbox", "Storage"],
        ["Catalog"] = ["Storage"],
        ["Sync"] = ["Outbox", "Catalog", "Cashier", "Fiscal", "Storage"], // Cashier: the operator roster, replaced like the catalog (ADR-0038)
        ["Outbox"] = ["Storage"],
        ["Tef"] = ["Storage"],
        ["Telemetry"] = ["Storage"],
        ["Fleet"] = ["Fiscal", "Storage"], // reports the A1 it signs with; never touches sales
        ["Peripherals"] = [],
        ["Storage"] = [],
    };

    private static readonly Dictionary<string, string> Prefixes = new()
    {
        ["Sales"] = "sales_",
        ["Cashier"] = "cash_",
        ["Returns"] = "returns_",
        ["Customers"] = "customer_",
        ["Fiscal"] = "fiscal_",
        ["Catalog"] = "catalog_",
        ["Outbox"] = "outbox_",
        ["Tef"] = "tef_",
        ["Fleet"] = "device_",
    };

    [Fact]
    public void EdgeComponents_FollowTheGraph()
    {
        foreach (var (component, allowed) in Allowed)
        {
            var forbidden = Allowed.Keys.Append("LocalApi")
                .Where(other => other != component && !allowed.Contains(other))
                .Select(other => Root + other)
                .ToArray();

            var result = Types.InAssembly(Edge).That().ResideInNamespace(Root + component)
                .Should().NotHaveDependencyOnAny(forbidden).GetResult();

            Assert.True(result.IsSuccessful,
                $"{component} reaches into another component: {string.Join(", ", result.FailingTypeNames ?? [])}");
        }
    }

    [Fact]
    public void NoComponent_TouchesAnotherComponentsTables()
    {
        var source = Path.Combine(RepoRoot(), "src", "Hosts", "RetailFlow.StoreEdge");
        var violations = new List<string>();

        foreach (var (component, prefix) in Prefixes)
        {
            foreach (var file in Directory.GetFiles(Path.Combine(source, component), "*.cs", SearchOption.AllDirectories))
            {
                foreach (Match match in TableReference().Matches(File.ReadAllText(file)))
                {
                    var table = match.Groups["table"].Value;
                    if (!table.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        violations.Add($"{Path.GetFileName(file)} ({component}) uses {table}");
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join("; ", violations));
    }

    [GeneratedRegex(@"\b(?:FROM|INTO|UPDATE|JOIN|TABLE(?: IF NOT EXISTS)?|ON)\s+(?<table>[a-z]+_[a-z_]+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex TableReference();

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RetailFlow.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("RetailFlow.slnx not found.");
    }
}
