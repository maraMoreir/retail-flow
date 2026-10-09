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
///   1  Catalog, Cashier, Payments, StockLedger, Fiscal, ErpIntegration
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
        ["RetailFlow.Sales", "RetailFlow.StockLedger", "RetailFlow.Fiscal"];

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

    [Fact]
    public void Modules_DoNotDependOnEachOther()
    {
        // Each module owns its own schema and exposes one public surface. Cross-module
        // reads go through that surface or an event - never a type reference, and never
        // a JOIN across schemas.
        foreach (var (assembly, self) in new[]
                 {
                     (Sales, "RetailFlow.Sales"),
                     (StockLedger, "RetailFlow.StockLedger"),
                     (Fiscal, "RetailFlow.Fiscal"),
                 })
        {
            var others = AllModules.Where(m => m != self).ToArray();

            var result = Types.InAssembly(assembly)
                .Should()
                .NotHaveDependencyOnAny(others)
                .GetResult();

            Assert.True(result.IsSuccessful, $"{self}: {Describe(result)}");
        }
    }

    [Fact]
    public void Fiscal_IsReferencedByNoModule()
    {
        // The counterintuitive one, and the reason it holds: Fiscal serves both Sales and
        // Returns. If it depended on Sales, a return would have to go through a sale just
        // to issue a document. So it takes a neutral request and is reached by event.
        foreach (var (assembly, name) in new[] { (Sales, "Sales"), (StockLedger, "StockLedger") })
        {
            var result = Types.InAssembly(assembly)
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
        foreach (var assembly in new[] { Sales, StockLedger, Fiscal })
        {
            var result = Types.InAssembly(assembly)
                .Should()
                .NotHaveDependencyOnAny("Microsoft.EntityFrameworkCore", "Wolverine", "Npgsql", "StackExchange.Redis")
                .GetResult();

            Assert.True(result.IsSuccessful, $"{assembly.GetName().Name}: {Describe(result)}");
        }
    }

    private static string Describe(TestResult result) =>
        result.IsSuccessful
            ? "ok"
            : "offending types: " + string.Join(", ", result.FailingTypeNames ?? []);
}
