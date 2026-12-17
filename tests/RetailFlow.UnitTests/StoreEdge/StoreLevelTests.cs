using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetailFlow.StoreEdge;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.LocalApi;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Sync;

namespace RetailFlow.UnitTests.StoreEdge;

/// <summary>
/// The store's level as the till shows it (ADR-0037): the sync tells whether the cloud
/// answered, the contingency controller whether SEFAZ did, and the two never mix (ADR-0029).
/// </summary>
public sealed class StoreLevelTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rf-edge-level-{Guid.NewGuid():N}.db");
    private readonly IOptions<EdgeOptions> _options = Options.Create(new EdgeOptions { StoreId = Guid.CreateVersion7(), DeviceId = Guid.CreateVersion7() });
    private readonly ManualClock _time = new(new DateTimeOffset(2026, 12, 8, 15, 0, 0, TimeSpan.Zero));
    private readonly ContingencyController _contingency = new();
    private readonly SettableFreeSpace _free = new();

    private RetailFlow.StoreEdge.Storage.LocalDatabase _db = null!;
    private LocalOutbox _outbox = null!;
    private CloudLink _link = null!;

    public async Task InitializeAsync()
    {
        _db = EdgeTestDatabase.Create(_file);
        await _db.EnsureCreatedAsync();
        _outbox = new LocalOutbox(_db);
        _link = new CloudLink(_time);
    }

    public Task DisposeAsync()
    {
        EdgeTestDatabase.Delete(_db, _file);
        return Task.CompletedTask;
    }

    private async Task SyncAgainstAsync(Func<HttpRequestMessage, HttpResponseMessage> cloud)
    {
        using var sync = new CloudSyncWorker(_outbox, new EdgeCatalog(_db), new NumberRangeStore(_db, RetailFlow.SharedKernel.Identity.DeviceId.From(_options.Value.DeviceId)),
            new EdgeFiscalDocuments(_db), new FiscalSettings(), new Cloud(cloud), _options, _time, NullLogger<CloudSyncWorker>.Instance, _link);
        await sync.RunOnceAsync();
    }

    private async Task<StoreStatusResponse> StatusAsync() =>
        Assert.IsType<Ok<StoreStatusResponse>>(await StoreStatus.GetAsync(_link, _contingency, _outbox, Disk, CancellationToken.None)).Value!;

    private DiskSpace Disk => new(_free, new DiskSettings(WarnBelowBytes: 2_000_000_000, RefuseBelowBytes: 250_000_000));

    private static HttpResponseMessage NothingNew(HttpRequestMessage _) => new(HttpStatusCode.NoContent);

    /// <summary>
    /// ADR-0030, "disco quase cheio": the till is told while there is still room, and at the
    /// refusal line no card is charged - the sale is stopped before it starts, never by a
    /// write failing halfway. An unreadable volume does not stop a store.
    /// </summary>
    [Fact]
    public async Task ADiskRunningOut_IsAnnouncedFirst_ThenNewChargesAreRefusedUpFront()
    {
        _free.Bytes = 5_000_000_000;
        Assert.Empty((await StatusAsync()).Conditions);

        _free.Bytes = 1_500_000_000;
        var low = await StatusAsync();
        Assert.Equal([StoreStatus.DiskLow], low.Conditions);
        Assert.Equal(("low", 1_500_000_000L), (low.Disk!.State, low.Disk.FreeBytes!.Value));
        Assert.Equal(0, low.Level); // still selling

        var concentrator = new CountingConcentrator();
        var tef = new RetailFlow.StoreEdge.Tef.TefAdapter(concentrator, _db, _time);
        var body = new TefAuthorizeRequest(Guid.CreateVersion7(), "credit", 10m);
        Assert.IsType<Ok<RetailFlow.Payments.TefReference>>(await LocalApiEndpoints.AuthorizeTefAsync(body, tef, Disk, CancellationToken.None));

        _free.Bytes = 100_000_000;
        Assert.Equal([StoreStatus.DiskFull], (await StatusAsync()).Conditions);
        var refused = Assert.IsType<ProblemHttpResult>(await LocalApiEndpoints.AuthorizeTefAsync(body with { Key = Guid.CreateVersion7() }, tef, Disk, CancellationToken.None));
        Assert.Equal((507, DiskSpace.Full), (refused.StatusCode, refused.ProblemDetails.Title));
        Assert.Equal(1, concentrator.Calls); // the card was never asked

        _free.Bytes = null;
        Assert.Empty((await StatusAsync()).Conditions);
    }

    /// <summary>
    /// ADR-0030, "relógio desajustado": the store's clock decides which price is valid and
    /// stamps the NFC-e. The cloud's Date header shows how far off it is; past the tolerance
    /// the till names it, instead of prices and fiscal deadlines going wrong in silence.
    /// </summary>
    [Fact]
    public async Task AStoreClockMinutesOff_IsNamed_WithinToleranceItIsNot()
    {
        await SyncAgainstAsync(_ => Dated(_time.GetUtcNow().AddSeconds(40)));
        var close = await StatusAsync();
        Assert.Empty(close.Conditions);
        Assert.Equal(40, close.Cloud.ClockOffsetSeconds!.Value, 1);

        await SyncAgainstAsync(_ => Dated(_time.GetUtcNow().AddMinutes(-7))); // the store is seven minutes fast
        var skewed = await StatusAsync();
        Assert.Equal([StoreStatus.ClockSkew], skewed.Conditions);
        Assert.Equal(-420, skewed.Cloud.ClockOffsetSeconds!.Value, 1);
        Assert.Equal(0, skewed.Level); // still selling: named, not stopped

        await SyncAgainstAsync(NothingNew); // an answer without a Date keeps the last measure
        Assert.Equal([StoreStatus.ClockSkew], (await StatusAsync()).Conditions);
    }

    private static HttpResponseMessage Dated(DateTimeOffset at)
    {
        var response = new HttpResponseMessage(HttpStatusCode.NoContent);
        response.Headers.Date = at;
        return response;
    }

    private sealed class SettableFreeSpace : IFreeSpace
    {
        public long? Bytes { get; set; }

        public long? FreeBytes() => Bytes;
    }

    private sealed class CountingConcentrator : RetailFlow.StoreEdge.Tef.ITefConcentrator
    {
        public int Calls { get; private set; }

        public Task<RetailFlow.Payments.TefReference> AuthorizeAsync(RetailFlow.StoreEdge.Tef.TefRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new RetailFlow.Payments.TefReference("NSU" + Calls, "TX" + Calls, "AUTH"));
        }
    }

    [Fact]
    public async Task BeforeTheFirstCycle_TheCloudIsUnknown_NotOffline()
    {
        var status = await StatusAsync();
        Assert.Equal(0, status.Level);
        Assert.Equal("unknown", status.Cloud.State);
    }

    [Fact]
    public async Task TheCloudAnswering_IsLevel0_WithTheTimeOfContact()
    {
        await SyncAgainstAsync(NothingNew);

        var status = await StatusAsync();
        Assert.Equal(0, status.Level);
        Assert.Equal("online", status.Cloud.State);
        Assert.Equal(_time.GetUtcNow(), status.Cloud.LastContact);
    }

    [Fact]
    public async Task ALinkDown_IsLevel1_AndKeepsTheLastContact()
    {
        await SyncAgainstAsync(NothingNew);
        var contact = _time.GetUtcNow();
        _time.Advance(TimeSpan.FromMinutes(10));

        await SyncAgainstAsync(_ => throw new HttpRequestException("link down"));

        var status = await StatusAsync();
        Assert.Equal(1, status.Level);
        Assert.Equal([StoreStatus.CloudUnreachable], status.Conditions);
        Assert.Equal(contact, status.Cloud.LastContact); // "prices frozen since"
        Assert.Equal("unreachable", status.Cloud.Problem);
    }

    [Fact]
    public async Task AGatewayWithNothingBehindIt_CountsAsTheCloudDown()
    {
        await SyncAgainstAsync(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));

        var status = await StatusAsync();
        Assert.Equal(1, status.Level);
        Assert.Equal("http_502", status.Cloud.Problem);
    }

    [Fact]
    public async Task SefazOut_IsLevel2_WithTheCloudUp_AndBothAreNamedWhenBothAreOut()
    {
        await SyncAgainstAsync(NothingNew);
        for (var i = 0; i < 3; i++) _contingency.RecordSefazFailure();

        var sefazOnly = await StatusAsync();
        Assert.Equal(2, sefazOnly.Level);
        Assert.Equal([StoreStatus.SefazContingency], sefazOnly.Conditions);

        await SyncAgainstAsync(_ => throw new HttpRequestException("link down"));
        var both = await StatusAsync();
        Assert.Equal(2, both.Level);
        Assert.Equal([StoreStatus.CloudUnreachable, StoreStatus.SefazContingency], both.Conditions);
    }

    [Fact]
    public async Task WhatWaitsForTheCloud_IsCountedFromItsOldestMessage()
    {
        var first = _time.GetUtcNow();
        await _outbox.EnqueueAsync(Message(first));
        await _outbox.EnqueueAsync(Message(first.AddMinutes(5)));

        var status = await StatusAsync();
        Assert.Equal(2, status.Outbox.Pending);
        Assert.Equal(first, status.Outbox.OldestAt);
    }

    private static RetailFlow.Coordination.EventualConsistency.OutboxMessage Message(DateTimeOffset at) =>
        new()
        {
            Tenant = RetailFlow.SharedKernel.Identity.TenantId.From(Guid.CreateVersion7()),
            OccurredAt = at,
            AggregateId = Guid.CreateVersion7(),
            Type = "retail.sales.completed.v1",
            Payload = "{}",
        };

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Cloud(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(respond)) { BaseAddress = new Uri("http://gateway.test/") };

        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(respond(request));
        }
    }
}
