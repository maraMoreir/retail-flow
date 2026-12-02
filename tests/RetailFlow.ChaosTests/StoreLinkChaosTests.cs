using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetailFlow.ChaosTests.Network;
using RetailFlow.Coordination.EventualConsistency;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.StoreEdge;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Customers;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Fleet;
using RetailFlow.StoreEdge.LocalApi;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Returns;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Sync;
using RetailFlow.StoreEdge.Tef;

namespace RetailFlow.ChaosTests;

/// <summary>
/// ADR-0030's chaos list for the link between a store and the cloud, with the link broken
/// at the socket - the real Edge sync worker and customer desk, the real encrypted SQLite,
/// a real HTTP server on the far side, and a proxy in between that resets, hangs, loses
/// the answer or cuts it short. What must hold in every case: nothing is confirmed that the
/// cloud did not confirm, nothing is lost, and the worker is still alive for the next try.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001", Justification = "xUnit owns the lifetime: everything is disposed in IAsyncLifetime.DisposeAsync.")]
public sealed class StoreLinkChaosTests : IAsyncLifetime
{
    private static readonly TimeSpan LinkTimeout = TimeSpan.FromSeconds(1.5);

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rf-chaos-{Guid.NewGuid():N}.db");
    private readonly IOptions<EdgeOptions> _options = Options.Create(new EdgeOptions
    {
        StoreId = Guid.CreateVersion7(),
        DeviceId = Guid.CreateVersion7(),
        CustomerLookupTimeout = TimeSpan.FromSeconds(1),
    });

    private FakeCloud _cloud = null!;
    private ChaosProxy _link = null!;
    private LocalDatabase _db = null!;
    private LocalOutbox _outbox = null!;
    private CloudSyncWorker _sync = null!;

    public async Task InitializeAsync()
    {
        _cloud = await FakeCloud.StartAsync();
        _link = new ChaosProxy(_cloud.EndPoint);
        _db = new LocalDatabase(_file, "chaos-only-key",
            [new OutboxSchema(), new CashSchema(), new SalesSchema(), new ReturnsSchema(), new CustomersSchema(),
             new CatalogSchema(), new FiscalSchema(), new TefSchema(), new DeviceSchema()]);
        await _db.EnsureCreatedAsync();
        _outbox = new LocalOutbox(_db);
        _sync = new CloudSyncWorker(_outbox, new EdgeCatalog(_db), new NumberRangeStore(_db, _options.Value.Device),
            new EdgeFiscalDocuments(_db), new FiscalSettings(), new ThroughTheLink(_link.Address), _options, TimeProvider.System,
            NullLogger<CloudSyncWorker>.Instance);
    }

    public async Task DisposeAsync()
    {
        _sync.Dispose();
        await _link.DisposeAsync();
        await _cloud.DisposeAsync();
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { _file, _file + "-wal", _file + "-shm" })
        {
            if (File.Exists(f)) File.Delete(f);
        }
    }

    [Fact]
    public async Task ALinkThatResets_LeavesEverythingPending_AndTheNextTrySendsIt()
    {
        await EnqueueSalesAsync(2);
        _link.Fault = LinkFault.Reset;

        await _sync.RunOnceAsync();

        Assert.Equal(2, await _outbox.PendingCountAsync());
        Assert.Empty(_cloud.Batches);

        _link.Fault = LinkFault.None;
        await _sync.RunOnceAsync();
        Assert.Equal(0, await _outbox.PendingCountAsync());
    }

    [Fact]
    public async Task ALinkThatHangs_CostsOneTimeout_NotTheWorker()
    {
        await EnqueueSalesAsync(1);
        _link.Fault = LinkFault.Blackhole;

        var clock = Stopwatch.StartNew();
        await _sync.RunOnceAsync(); // must come back on its own: a hung socket is not an exception to die of

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"took {clock.Elapsed}");
        Assert.Equal(1, await _outbox.PendingCountAsync());
    }

    [Fact]
    public async Task AnAnswerLostOnTheWayBack_IsResentAsTheSameMessages_AndConfirmedOnce()
    {
        var sent = await EnqueueSalesAsync(2);
        _link.Fault = LinkFault.LoseResponse;

        await _sync.RunOnceAsync();

        // The cloud has them - the store cannot know that, so it must not assume it.
        Assert.Single(_cloud.Batches);
        Assert.Equal(2, await _outbox.PendingCountAsync());

        _link.Fault = LinkFault.None;
        await _sync.RunOnceAsync();

        // Resent with the same aggregate ids: the cloud's Idempotency-Key, which makes the
        // second arrival a replay (EdgeSyncTests proves that half against real Postgres).
        var batches = _cloud.Batches.ToArray();
        Assert.Equal(2, batches.Length);
        Assert.Equal(sent, batches[0].Select(m => m.AggregateId));
        Assert.Equal(batches[0], batches[1]);
        Assert.Equal(0, await _outbox.PendingCountAsync());
    }

    [Fact]
    public async Task AnAnswerCutShort_IsNotASuccess()
    {
        await EnqueueSalesAsync(2);
        _link.Fault = LinkFault.CutResponse;
        _link.CutAfterBytes = 10;

        await _sync.RunOnceAsync();

        Assert.Single(_cloud.Batches);
        Assert.Equal(2, await _outbox.PendingCountAsync());
    }

    [Fact]
    public async Task ACompleteAnswerWithBrokenJson_IsNotASuccess_AndDoesNotKillTheWorker()
    {
        await EnqueueSalesAsync(1);
        _cloud.AnswerWithTruncatedJson = true;

        await _sync.RunOnceAsync();

        Assert.Equal(1, await _outbox.PendingCountAsync());

        _cloud.AnswerWithTruncatedJson = false;
        await _sync.RunOnceAsync();
        Assert.Equal(0, await _outbox.PendingCountAsync());
    }

    [Fact]
    public async Task ACustomerLookupOnAHungLink_FallsBackToTheCardAlreadyHere_WithinItsOwnTimeout()
    {
        const string cpf = "52998224725";
        _cloud.Customers[cpf] = new { customerId = Guid.CreateVersion7(), code = "1000042", name = "ANA PEREIRA" };
        var desk = new CustomerDesk(new CloudCustomerLookup(new ThroughTheLink(_link.Address)), new EdgeCustomers(_db), _options, TimeProvider.System);
        Assert.Equal(200, (await desk.LookupAsync(new CustomerLookupRequest(cpf))).Status);

        _link.Fault = LinkFault.Blackhole;
        var clock = Stopwatch.StartNew();
        var answer = await desk.LookupAsync(new CustomerLookupRequest(cpf));

        Assert.Equal(200, answer.Status);
        Assert.Contains("\"source\":\"cache\"", answer.Json, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"the till waited {clock.Elapsed}");
    }

    private async Task<Guid[]> EnqueueSalesAsync(int count)
    {
        var ids = new Guid[count];
        for (var i = 0; i < count; i++)
        {
            ids[i] = Guid.CreateVersion7();
            await _outbox.EnqueueAsync(new OutboxMessage
            {
                Tenant = _options.Value.Tenant,
                OccurredAt = DateTimeOffset.UtcNow,
                AggregateId = ids[i],
                Type = "sale.completed.v1",
                Payload = "{}",
            });
        }

        return ids;
    }

    /// <summary>The Edge's gateway client, pointed at the broken link, with its own short timeout.</summary>
    private sealed class ThroughTheLink(Uri link) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new SocketsHttpHandler { ConnectTimeout = LinkTimeout })
        {
            BaseAddress = link,
            Timeout = LinkTimeout,
        };
    }
}
