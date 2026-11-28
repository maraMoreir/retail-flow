using System.Net;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetailFlow.Coordination.EventualConsistency;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Coordination.Partitioning;
using RetailFlow.Payments;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreEdge;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Sync;
using RetailFlow.StoreEdge.Tef;

namespace RetailFlow.UnitTests.StoreEdge;

/// <summary>Real SQLite, one throwaway file per test.</summary>
public sealed class StoreEdgeTests : IAsyncLifetime
{
    private static readonly TenantId Tenant = TenantId.From(Guid.CreateVersion7());
    private static readonly DeviceId Device = DeviceId.From(Guid.CreateVersion7());
    private static readonly DateTimeOffset T0 = new(2026, 11, 14, 8, 0, 0, TimeSpan.FromHours(-3));

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rf-edge-{Guid.NewGuid():N}.db");
    private LocalDatabase _db = null!;

    public async Task InitializeAsync()
    {
        _db = EdgeTestDatabase.Create(_file);
        await _db.EnsureCreatedAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _file, _file + "-wal", _file + "-shm" })
        {
            if (File.Exists(f)) File.Delete(f);
        }

        return Task.CompletedTask;
    }

    private static OutboxMessage Message(string type = "SaleCompleted") => new()
    {
        Tenant = Tenant,
        OccurredAt = T0,
        AggregateId = Guid.CreateVersion7(),
        Type = type,
        Payload = "{}",
    };

    [Fact]
    public async Task Outbox_KeepsOrder_AndOnlyConfirmationRemovesFromPending()
    {
        var outbox = new LocalOutbox(_db);
        await outbox.EnqueueAsync(Message("A"));
        await outbox.EnqueueAsync(Message("B"));
        await outbox.EnqueueAsync(Message("C"));

        var pending = await outbox.PendingAsync(10);
        Assert.Equal(["A", "B", "C"], pending.Select(m => m.Type));

        await outbox.RecordFailureAsync([pending[0].Id], "offline");
        await outbox.ConfirmAsync([pending[1].Id], T0);

        var left = await outbox.PendingAsync(10);
        Assert.Equal(["A", "C"], left.Select(m => m.Type));
        Assert.Equal(1, left[0].Attempts);
    }

    [Fact]
    public async Task Outbox_EnqueuedInARolledBackTransaction_LeavesNothing()
    {
        var outbox = new LocalOutbox(_db);
        await using (var connection = await _db.OpenAsync())
        await using (var tx = (SqliteTransaction)await connection.BeginTransactionAsync())
        {
            await outbox.EnqueueAsync(Message(), tx);
            await tx.RollbackAsync();
        }

        Assert.Empty(await outbox.PendingAsync(10));
    }

    [Fact]
    public async Task NumberRange_HandsOutEachNumberOnce_AcrossRestarts()
    {
        await new NumberRangeStore(_db, Device).SaveLeaseAsync(NumberRange.Lease(Device, 65, 1, 100, 102));

        var first = new NumberRangeStore(_db, Device);
        Assert.Equal(100, await first.TakeAsync(65, 1));

        var afterRestart = new NumberRangeStore(_db, Device);
        Assert.Equal(101, await afterRestart.TakeAsync(65, 1));
        Assert.Equal(102, await afterRestart.TakeAsync(65, 1));
        Assert.Null(await afterRestart.TakeAsync(65, 1));
        Assert.Equal(0, await afterRestart.RemainingAsync(65, 1));
    }

    [Fact]
    public async Task NumberRange_OfAnotherDevice_IsNeverUsed()
    {
        var other = DeviceId.From(Guid.CreateVersion7());
        await new NumberRangeStore(_db, other).SaveLeaseAsync(NumberRange.Lease(other, 65, 1, 1, 1000));

        Assert.Null(await new NumberRangeStore(_db, Device).TakeAsync(65, 1));
    }

    [Fact]
    public async Task Tef_ARetryWithTheSameKey_DoesNotChargeTwice()
    {
        var concentrator = new CountingConcentrator();
        var tef = new TefAdapter(concentrator, _db, TimeProvider.System);
        var request = new TefRequest(IdempotencyKey.New(), new Money(59.90m, Currency.BRL), "credit");

        var first = await tef.AuthorizeAsync(request);
        var retry = await new TefAdapter(concentrator, _db, TimeProvider.System).AuthorizeAsync(request);

        Assert.Equal(1, concentrator.Calls);
        Assert.Equal(first, retry);
    }

    [Fact]
    public void Contingency_NeedsConsecutiveFailuresToEnter_AndSuccessesToLeave()
    {
        var c = new ContingencyController(failuresToEnter: 3, successesToLeave: 2);

        c.RecordSefazFailure();
        c.RecordSefazFailure();
        c.RecordSefazSuccess(); // a hiccup, not an outage
        c.RecordSefazFailure();
        Assert.Equal(EmissionType.Normal, c.Current);

        c.RecordSefazFailure();
        c.RecordSefazFailure();
        Assert.Equal(EmissionType.OfflineContingency, c.Current);

        c.RecordSefazSuccess();
        Assert.Equal(EmissionType.OfflineContingency, c.Current);
        c.RecordSefazSuccess();
        Assert.Equal(EmissionType.Normal, c.Current);
    }

    [Fact]
    public async Task TheReplica_SurvivesARestart_AndPricesAtTheRightInstant()
    {
        var midnight = new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.FromHours(-3));
        await new EdgeCatalog(_db).ApplyAsync(new CatalogDelta("w1",
            [new ReplicatedProduct("SKU", "CAFE", null, "UN", new RetailFlow.Fiscal.Taxation.TaxClassification("09012100", null, 0, "5102", RetailFlow.Fiscal.Taxation.IcmsTreatment.Taxed, 18m))],
            [
                new PriceRuleDocument("list", "list", null, T0.AddDays(-30), null, "SKU", 10m),
                new PriceRuleDocument("promo", "promotional", null, midnight, null, "SKU", 8.5m),
            ],
            []));

        var afterReboot = new EdgeCatalog(_db);
        await afterReboot.LoadAsync();
        StoreId store = StoreId.From(Guid.CreateVersion7());
        RetailFlow.StoreCatalog.Pricing.CartLine[] cart = [new(1, new ProductCode("SKU"), Quantity.Of(1))];

        Assert.Equal(10m, afterReboot.Price(cart, store, midnight.AddSeconds(-1), Currency.BRL).Lines.Single().UnitPrice.Value);
        Assert.Equal(8.5m, afterReboot.Price(cart, store, midnight, Currency.BRL).Lines.Single().UnitPrice.Value);
        Assert.Equal("w1", await afterReboot.WatermarkAsync());
    }

    [Fact]
    public async Task CloudSync_Offline_KeepsEverythingPending()
    {
        var outbox = new LocalOutbox(_db);
        await outbox.EnqueueAsync(Message());

        var confirmed = await Worker(outbox, _ => throw new HttpRequestException("no route to host")).PushOnceAsync();

        Assert.Equal(0, confirmed);
        Assert.Equal(1, (await outbox.PendingAsync(10)).Single().Attempts);
    }

    [Fact]
    public async Task CloudSync_Rejected_KeepsEverythingPending()
    {
        var outbox = new LocalOutbox(_db);
        await outbox.EnqueueAsync(Message());

        await Worker(outbox, _ => new HttpResponseMessage(HttpStatusCode.UpgradeRequired)).PushOnceAsync();

        Assert.Single(await outbox.PendingAsync(10));
    }

    [Fact]
    public async Task CloudSync_ConfirmsOnlyOn2xx()
    {
        var outbox = new LocalOutbox(_db);
        await outbox.EnqueueAsync(Message());
        await outbox.EnqueueAsync(Message());
        HttpRequestMessage? sent = null;

        var pending = await outbox.PendingAsync(10);
        var confirmed = await Worker(outbox, r =>
        {
            sent = r;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = System.Net.Http.Json.JsonContent.Create(new SyncResponse([.. pending.Select(p => new SyncResult(p.Id, 201, null))])),
            };
        }).PushOnceAsync();

        Assert.Equal(2, confirmed);
        Assert.Empty(await outbox.PendingAsync(10));
        Assert.EndsWith(CloudSyncWorker.SyncPath, sent!.RequestUri!.AbsolutePath, StringComparison.Ordinal);
    }

    private CloudSyncWorker Worker(LocalOutbox outbox, Func<HttpRequestMessage, HttpResponseMessage> respond) => new(
        outbox,
        new EdgeCatalog(_db),
        new NumberRangeStore(_db, Device),
        new EdgeFiscalDocuments(_db),
        new FiscalSettings(),
        new StubHttpClientFactory(respond),
        Options.Create(new EdgeOptions { SyncBatchSize = 50 }),
        TimeProvider.System,
        NullLogger<CloudSyncWorker>.Instance);

    private sealed class CountingConcentrator : ITefConcentrator
    {
        public int Calls { get; private set; }

        public Task<TefReference> AuthorizeAsync(TefRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new TefReference($"NSU{Calls:000000}", $"SITEF-{Calls}", "A1B2C3"));
        }
    }

    private sealed class StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new StubHandler(respond)) { BaseAddress = new Uri("http://gateway.test/") };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
