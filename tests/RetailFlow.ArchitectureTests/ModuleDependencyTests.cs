using System.Reflection;
using NetArchTest.Rules;

namespace RetailFlow.ArchitectureTests;

/// <summary>
/// The dependency graph from docs/ADRs/ADR-0022-grafo-de-dependencia-entre-modulos.md,
/// as executable checks. One assembly per module is what makes these enforceable at all:
/// a cycle becomes a compile error rather than something review has to catch.
///
/// Layers (dependencies point downwards, never up):
///   3  Returns
///   2  Sales
///   1  Catalog, Cashier, Payments, StockLedger, Fiscal, ErpIntegration, DeviceManagement, Customers
///   0  Contracts, SharedKernel
/// </summary>
public class ModuleDependencyTests
{
    private static readonly Assembly SharedKernel = Assembly.Load("RetailFlow.SharedKernel");
    private static readonly Assembly Coordination = Assembly.Load("RetailFlow.Coordination");
    private static readonly Assembly Contracts = Assembly.Load("RetailFlow.Contracts");
    private static readonly Assembly Sales = Assembly.Load("RetailFlow.Sales");
    private static readonly Assembly StockLedger = Assembly.Load("RetailFlow.StockLedger");
    private static readonly Assembly Fiscal = Assembly.Load("RetailFlow.Fiscal");
    private static readonly Assembly Platform = Assembly.Load("RetailFlow.Platform");

    private const string Hosts = "RetailFlow.Api";
    private static readonly string[] AllModules =
        ["RetailFlow.Sales", "RetailFlow.StockLedger", "RetailFlow.Fiscal", "RetailFlow.Returns",
         "RetailFlow.Cashier", "RetailFlow.Payments", "RetailFlow.StoreCatalog", "RetailFlow.ErpIntegration",
         "RetailFlow.DeviceManagement", "RetailFlow.Customers"];

    [Fact]
    public void SharedKernel_DependsOnNothing()
    {
        // Layer 0. Value objects and identity only - no persistence, no messaging, no
        // business rule belonging to any one context. The moment it depends on something
        // it stops being a shared kernel and becomes a shared mess.
        var result = Types.InAssembly(SharedKernel)
            .Should()
            .NotHaveDependencyOnAny(
                "RetailFlow.Coordination", "RetailFlow.Contracts", "RetailFlow.Platform",
                "RetailFlow.Api", "RetailFlow.Workers",
                "Microsoft.EntityFrameworkCore", "Wolverine", "StackExchange.Redis", "RabbitMQ")
            .GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    [Fact]
    public void Coordination_DependsOnlyOnSharedKernel()
    {
        // The three pillars - partitioning, idempotency, eventual consistency - are
        // primitives, not infrastructure. They describe the contract; Platform implements it.
        var result = Types.InAssembly(Coordination)
            .Should()
            .NotHaveDependencyOnAny(
                "RetailFlow.Contracts", "RetailFlow.Platform", "RetailFlow.Api", "RetailFlow.Workers",
                "Microsoft.EntityFrameworkCore", "Wolverine")
            .GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    [Fact]
    public void Contracts_DependsOnlyOnSharedKernel()
    {
        var result = Types.InAssembly(Contracts)
            .Should()
            .NotHaveDependencyOnAny(
                "RetailFlow.Platform", "RetailFlow.Api", "RetailFlow.Workers", "Microsoft.EntityFrameworkCore")
            .GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    /// <summary>
    /// The allowed module-to-module edges, exactly as drawn in ADR-0022. Anything not
    /// listed is forbidden. Sales orchestrates the leaves; Returns sits above Sales because
    /// a return without a sale does not exist - the one deliberate upward-facing edge.
    /// </summary>
    private static readonly Dictionary<string, string[]> AllowedModuleEdges = new()
    {
        ["RetailFlow.Returns"] = ["RetailFlow.Sales", "RetailFlow.StockLedger", "RetailFlow.Payments", "RetailFlow.Cashier"],
        ["RetailFlow.Sales"] = ["RetailFlow.StoreCatalog", "RetailFlow.Cashier", "RetailFlow.StockLedger", "RetailFlow.Payments"],
        ["RetailFlow.StoreCatalog"] = [],
        ["RetailFlow.Cashier"] = [],
        ["RetailFlow.Payments"] = [],
        ["RetailFlow.StockLedger"] = [],
        ["RetailFlow.Fiscal"] = [],
        ["RetailFlow.ErpIntegration"] = [],
        ["RetailFlow.DeviceManagement"] = [],
        ["RetailFlow.Customers"] = [],
    };

    [Fact]
    public void ModuleEdges_FollowTheDependencyGraph()
    {
        // Each module owns its own schema and exposes one public surface. A reference that
        // is not in the graph is a boundary violation, caught here instead of in review.
        var modules = AllowedModuleEdges.Keys.ToArray();

        foreach (var (module, allowed) in AllowedModuleEdges)
        {
            var forbidden = modules.Where(m => m != module && !allowed.Contains(m)).ToArray();

            var result = Types.InAssembly(Assembly.Load(module))
                .Should()
                .NotHaveDependencyOnAny(forbidden)
                .GetResult();

            Assert.True(result.IsSuccessful, $"{module}: {Describe(result)}");
        }
    }

    [Fact]
    public void ErpIntegration_ReferencesNoDomainModule()
    {
        // Touches everything, references nothing: it talks to the domain only through
        // events. That is what keeps any one ERP's model from reaching the domain.
        var result = Types.InAssembly(Assembly.Load("RetailFlow.ErpIntegration"))
            .Should()
            .NotHaveDependencyOnAny(AllowedModuleEdges.Keys.Where(m => m != "RetailFlow.ErpIntegration").ToArray())
            .GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    [Fact]
    public void Fiscal_IsReferencedByNoModule()
    {
        // The counterintuitive one, and the reason it holds: Fiscal serves both Sales and
        // Returns. If it depended on Sales, a return would have to go through a sale just
        // to issue a document. So it takes a neutral request and is reached by event.
        foreach (var name in AllModules.Where(m => m != "RetailFlow.Fiscal"))
        {
            var result = Types.InAssembly(Assembly.Load(name))
                .Should()
                .NotHaveDependencyOn("RetailFlow.Fiscal")
                .GetResult();

            Assert.True(result.IsSuccessful, $"{name} must not reference Fiscal: {Describe(result)}");
        }
    }

    [Fact]
    public void Platform_DoesNotDependOnAnyModule()
    {
        // Infrastructure serves the modules; it does not know them. This is what lets the
        // host decide which assemblies Wolverine scans, instead of Platform reaching
        // upwards to find handlers.
        var result = Types.InAssembly(Platform)
            .Should()
            .NotHaveDependencyOnAny([.. AllModules, "RetailFlow.Api", "RetailFlow.Workers"])
            .GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    [Fact]
    public void NothingDependsOnAHost()
    {
        // Hosts are composition roots: the only place that knows every module. Nothing
        // may point back at them.
        foreach (var assembly in new[] { SharedKernel, Coordination, Contracts, Sales, StockLedger, Fiscal, Platform })
        {
            var result = Types.InAssembly(assembly)
                .Should()
                .NotHaveDependencyOnAny(Hosts, "RetailFlow.Workers")
                .GetResult();

            Assert.True(result.IsSuccessful, $"{assembly.GetName().Name}: {Describe(result)}");
        }
    }

    [Fact]
    public void Modules_DoNotDependOnPersistenceOrMessagingDirectly()
    {
        // A module describes behaviour; Platform decides how it is stored and transported.
        // Without this, swapping the broker or the ORM becomes a change inside the domain.
        foreach (var assembly in AllModules.Select(Assembly.Load))
        {
            var result = Types.InAssembly(assembly)
                .Should()
                .NotHaveDependencyOnAny("Microsoft.EntityFrameworkCore", "Wolverine", "Npgsql", "StackExchange.Redis")
                .GetResult();

            Assert.True(result.IsSuccessful, $"{assembly.GetName().Name}: {Describe(result)}");
        }
    }

    private static readonly (string Persistence, string Module)[] PersistenceAssemblies =
        [
            ("RetailFlow.Cashier.Persistence", "RetailFlow.Cashier"),
            ("RetailFlow.Sales.Persistence", "RetailFlow.Sales"),
            ("RetailFlow.Payments.Persistence", "RetailFlow.Payments"),
            ("RetailFlow.StockLedger.Persistence", "RetailFlow.StockLedger"),
            ("RetailFlow.StoreCatalog.Persistence", "RetailFlow.StoreCatalog"),
            ("RetailFlow.Returns.Persistence", "RetailFlow.Returns"),
            ("RetailFlow.Customers.Persistence", "RetailFlow.Customers"),
        ];

    [Fact]
    public void PersistenceAssemblies_KnowOnlyTheirOwnModule()
    {
        // Each module persists itself, in its own schema and DbContext. A persistence
        // assembly that reached into another module would rebuild the cross-schema
        // coupling the per-module DbContext exists to prevent.
        foreach (var (persistence, module) in PersistenceAssemblies)
        {
            // Its own module, plus what that module may see (Sales persistence maps the
            // CashSessionId and TefReference a Sale carries) - and no other persistence.
            var visible = AllowedModuleEdges[module].Append(module).ToHashSet();
            var others = AllModules.Where(m => !visible.Contains(m))
                .Concat(PersistenceAssemblies.Select(p => p.Persistence).Where(p => p != persistence))
                .ToArray();

            var result = Types.InAssembly(Assembly.Load(persistence))
                .Should()
                .NotHaveDependencyOnAny(others)
                .GetResult();

            Assert.True(result.IsSuccessful, $"{persistence}: {Describe(result)}");
        }
    }

    [Fact]
    public void NoDomainModule_ReferencesAPersistenceAssembly()
    {
        // Without this, Sales - which may reference Cashier - could reach CashierDbContext
        // directly, and the allowlist above would not notice.
        foreach (var assembly in AllModules.Select(Assembly.Load))
        {
            var result = Types.InAssembly(assembly)
                .Should()
                .NotHaveDependencyOnAny(PersistenceAssemblies.Select(p => p.Persistence).ToArray())
                .GetResult();

            Assert.True(result.IsSuccessful, $"{assembly.GetName().Name}: {Describe(result)}");
        }
    }

    private static string Describe(TestResult result) =>
        result.IsSuccessful
            ? "ok"
            : "offending types: " + string.Join(", ", result.FailingTypeNames ?? []);
}
