using RetailFlow.ErpConnector.Adapters;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Capabilities;
using RetailFlow.ErpIntegration.Divergences;
using RetailFlow.ErpIntegration.Ports;
using RetailFlow.ErpIntegration.Reconciliation;
using RetailFlow.ErpIntegration.Strategies;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.UnitTests.Modules;

public class ErpIntegrationTests
{
    private static readonly TenantId Client = TenantId.From(Guid.CreateVersion7());
    private static readonly HttpClient Http = new() { BaseAddress = new Uri("http://erp.test/") };

    [Fact]
    public void Sap_SyncsByDelta_ExceptPrices_WhichHaveNoChangeTimestamp()
    {
        var pipeline = CapabilityResolver.Resolve(new SapAdapter(Http));

        Assert.Equal(
            [new(SyncEntity.Catalog, SyncMode.Delta), new(SyncEntity.Price, SyncMode.FullSnapshot), new(SyncEntity.Stock, SyncMode.Delta), new(SyncEntity.Customer, SyncMode.Delta)],
            pipeline.Steps);
        Assert.True(pipeline.PublishesSales);
    }

    [Fact]
    public void Protheus_HasNoPriceStep_BecausePriceComesWithTheCatalog()
    {
        var pipeline = CapabilityResolver.Resolve(new ProtheusAdapter(Http));

        Assert.Equal([new(SyncEntity.Catalog, SyncMode.Delta), new(SyncEntity.Stock, SyncMode.FullSnapshot), new(SyncEntity.Customer, SyncMode.Delta)], pipeline.Steps);
        Assert.DoesNotContain(typeof(IPriceProvider), typeof(ProtheusAdapter).GetInterfaces());
    }

    [Fact]
    public void Sankhya_HasNoStockStep_AndReceivesPricesByPush()
    {
        var pipeline = CapabilityResolver.Resolve(new SankhyaAdapter(new FolderFileDrop("in", "out")));

        Assert.Equal([new(SyncEntity.Catalog, SyncMode.FullSnapshot), new(SyncEntity.Price, SyncMode.Push), new(SyncEntity.Customer, SyncMode.FullSnapshot)], pipeline.Steps);
        Assert.DoesNotContain(typeof(IStockProvider), typeof(SankhyaAdapter).GetInterfaces());
    }

    [Fact]
    public void ACapabilityWithoutItsPort_StopsTheProcessAtStartup()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => CapabilityResolver.Resolve(new LyingAdapter()));
        Assert.Contains("Stock", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Delta_ResumesFromTheLastSavedPage_AfterDyingHalfway()
    {
        var pages = new Dictionary<string, Page<string>>
        {
            ["w0"] = new(["a", "b"], "w1", IsLast: false),
            ["w1"] = new(["c"], "w2", IsLast: false),
            ["w2"] = new(["d"], "w3", IsLast: true),
        };
        var watermarks = new MemoryWatermarks { Value = "w0" };
        var sink = new MemorySink();
        var failOnce = true;

        Task<Page<string>> Source(string? position, CancellationToken _)
        {
            if (position == "w2" && failOnce)
            {
                failOnce = false;
                throw new TimeoutException("ERP went away");
            }

            return Task.FromResult(pages[position!]);
        }

        var delta = new DeltaStrategy<string>(Source, sink, watermarks);
        await Assert.ThrowsAsync<TimeoutException>(() => delta.RunAsync(Client, SyncEntity.Catalog));
        Assert.Equal("w2", watermarks.Value);

        var outcome = await delta.RunAsync(Client, SyncEntity.Catalog);

        Assert.Equal(1, outcome.Pages); // only the page it had not finished
        Assert.Equal("w3", watermarks.Value);
        Assert.Equal(["a", "b", "c", "d"], sink.Upserted);
    }

    [Fact]
    public async Task FullSnapshot_ThatDiesHalfway_NeverSwapsIn()
    {
        var sink = new MemorySink();
        var snapshot = new FullSnapshotStrategy<string>(
            (position, _) => position is null
                ? Task.FromResult(new Page<string>(["a"], "p2", IsLast: false))
                : throw new IOException("SFTP dropped"),
            sink);

        await Assert.ThrowsAsync<IOException>(() => snapshot.RunAsync(Client, SyncEntity.Catalog));

        Assert.True(sink.SnapshotStarted);
        Assert.False(sink.SnapshotCompleted);
    }

    [Fact]
    public void Reconciliation_TurnsEveryMismatchIntoAnOwnedDivergence()
    {
        Guid a = Guid.CreateVersion7(), b = Guid.CreateVersion7(), c = Guid.CreateVersion7();
        var now = new DateTimeOffset(2026, 11, 15, 6, 0, 0, TimeSpan.Zero);

        var report = ReconciliationReport.Compare(Client, BusinessDate.From(new DateOnly(2026, 11, 14)), [a, b], [b, c]);
        var divergences = report.ToDivergences("integracao@rede", now);

        Assert.False(report.Balanced);
        Assert.Equal([a], report.MissingInErp);
        Assert.Equal([c], report.UnknownToPdv);
        Assert.Collection(
            divergences,
            d => Assert.Equal((DivergenceKind.MissingInErp, a.ToString()), (d.Kind, d.Reference)),
            d => Assert.Equal((DivergenceKind.UnknownToPdv, c.ToString()), (d.Kind, d.Reference)));
        Assert.All(divergences, d => Assert.Equal(now + Divergence.DefaultDeadline, d.DueAt));
    }

    private sealed class LyingAdapter : IErpAdapter, ICatalogProvider
    {
        public string Name => "Lying";

        public ErpCapabilities Capabilities { get; } = new() { Catalog = SyncMode.Delta, Stock = SyncMode.Delta };

        public Task<Page<CatalogEntry>> GetCatalogAsync(string? watermark, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }

    private sealed class MemoryWatermarks : IWatermarkStore
    {
        public string? Value { get; set; }

        public Task<string?> GetAsync(TenantId client, SyncEntity entity, CancellationToken cancellationToken = default) =>
            Task.FromResult(Value);

        public Task SaveAsync(TenantId client, SyncEntity entity, string watermark, CancellationToken cancellationToken = default)
        {
            Value = watermark;
            return Task.CompletedTask;
        }
    }

    private sealed class MemorySink : IReplicaSink<string>
    {
        public List<string> Upserted { get; } = [];

        public bool SnapshotStarted { get; private set; }

        public bool SnapshotCompleted { get; private set; }

        public Task UpsertAsync(TenantId client, IReadOnlyList<string> items, CancellationToken cancellationToken = default)
        {
            Upserted.AddRange(items);
            return Task.CompletedTask;
        }

        public Task BeginSnapshotAsync(TenantId client, CancellationToken cancellationToken = default)
        {
            SnapshotStarted = true;
            return Task.CompletedTask;
        }

        public Task CompleteSnapshotAsync(TenantId client, CancellationToken cancellationToken = default)
        {
            SnapshotCompleted = true;
            return Task.CompletedTask;
        }
    }
}
