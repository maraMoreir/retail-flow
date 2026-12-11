extern alias erphost;

using System.Net;
using erphost::RetailFlow.ErpConnector;
using erphost::RetailFlow.ErpConnector.Storage;
using erphost::RetailFlow.ErpConnector.Sync;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using RetailFlow.Contracts.Sales;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Divergences;
using RetailFlow.SharedKernel.Identity;
using Testcontainers.PostgreSql;

namespace RetailFlow.IntegrationTests.Erp;

/// <summary>The connector's own schema on real Postgres, and the sale publication against a simulated SAP.</summary>
public sealed class ErpConnectorTests : IAsyncLifetime
{
    private static readonly TenantId Tenant = TenantId.From(Guid.CreateVersion7());

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private NpgsqlDataSource _db = null!;
    private ErpStore _store = null!;

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _db = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        _store = new ErpStore(new RetailFlow.Platform.Tenancy.TenantDatabase(_postgres.GetConnectionString(), null), new FakeTimeProvider(DateTimeOffset.UtcNow));
        await _store.EnsureSchemaAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    [Fact]
    public async Task TheDePara_GivesOneInternalId_EvenToConcurrentSyncs()
    {
        var ids = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => _store.GetOrCreateAsync(Tenant, SyncEntity.Catalog, "000123")));

        Assert.Single(ids.Distinct());
        Assert.Equal(ids[0], await _store.ResolveAsync(Tenant, SyncEntity.Catalog, "000123"));
        Assert.NotEqual(ids[0], await _store.GetOrCreateAsync(Tenant, SyncEntity.Catalog, "000124"));
    }

    [Fact]
    public async Task TheSameOpenDivergence_IsNotQueuedTwice()
    {
        Divergence D() => new(Guid.CreateVersion7(), Tenant, DivergenceKind.MissingInErp, "sale-1", "missing", "owner", DateTimeOffset.UtcNow.AddDays(2));

        await _store.EnqueueAsync([D()]);
        await _store.EnqueueAsync([D()]); // the daily job found it again

        Assert.Single(await _store.OpenDivergencesAsync(Tenant));
    }

    [Fact]
    public async Task ClosingADivergence_TakesItOffTheQueue_AndLetsReconciliationRaiseItAgain()
    {
        Divergence D() => new(Guid.CreateVersion7(), Tenant, DivergenceKind.RejectedByErp, "sale-9", "CFOP invalid", "owner", DateTimeOffset.UtcNow.AddDays(1));
        await _store.EnqueueAsync([D()]);
        var open = Assert.Single(await _store.OpenDivergencesAsync(Tenant));

        Assert.False(await _store.ResolveDivergenceAsync(TenantId.From(Guid.CreateVersion7()), open.Id, "admin", "fixed")); // another client's id space
        Assert.True(await _store.ResolveDivergenceAsync(Tenant, open.Id, "admin", "CFOP corrected in the ERP and resent"));
        Assert.False(await _store.ResolveDivergenceAsync(Tenant, open.Id, "admin", "twice")); // already closed
        Assert.Empty(await _store.OpenDivergencesAsync(Tenant));

        await _store.EnqueueAsync([D()]); // closed is not forever: if it comes back, it is open again
        Assert.Single(await _store.OpenDivergencesAsync(Tenant));
    }

    [Fact]
    public async Task Watermarks_ArePerClientAndEntity()
    {
        await _store.SaveAsync(Tenant, SyncEntity.Catalog, "2026-11-14T00:00:00Z|0");
        await _store.SaveAsync(Tenant, SyncEntity.Catalog, "2026-11-15T00:00:00Z|0");

        Assert.Equal("2026-11-15T00:00:00Z|0", await _store.GetAsync(Tenant, SyncEntity.Catalog));
        Assert.Null(await _store.GetAsync(Tenant, SyncEntity.Price));
    }

    [Fact]
    public async Task TheIntegrationScreen_SeesWatermarksAndSearchesTheDePara()
    {
        var client = TenantId.From(Guid.CreateVersion7());
        var other = TenantId.From(Guid.CreateVersion7());
        await _store.SaveAsync(client, SyncEntity.Stock, "2026-11-15T00:00:00Z|2");
        var milk = await _store.GetOrCreateAsync(client, SyncEntity.Catalog, "MAT-LEITE-01");
        await _store.GetOrCreateAsync(client, SyncEntity.Catalog, "MAT-CAFE-01");
        await _store.GetOrCreateAsync(client, SyncEntity.Customer, "C-0001");
        await _store.GetOrCreateAsync(other, SyncEntity.Catalog, "MAT-LEITE-01");

        Assert.Equal(("Stock", "2026-11-15T00:00:00Z|2"), (await _store.WatermarksAsync(client)) is [var w] ? (w.Entity, w.Watermark) : default);
        var counts = await _store.MappingCountsAsync(client);
        Assert.Equal((2L, 1L), (counts["Catalog"], counts["Customer"]));

        // By ERP code (any case, any part), by our id (pasted in any case), and narrowed to one entity; never another client's.
        Assert.Equal([milk], (await _store.MappingsAsync(client, null, "leite", 0, 50)).Items.Select(m => m.InternalId));
        Assert.Equal([milk], (await _store.MappingsAsync(client, null, milk.ToString().ToUpperInvariant(), 0, 50)).Items.Select(m => m.InternalId));
        Assert.Equal(["C-0001"], (await _store.MappingsAsync(client, "Customer", null, 0, 50)).Items.Select(m => m.ErpCode));

        // Paged: two per page gives 2 + 1, every page knows the total, and a page past the end is empty but still counts.
        var first = await _store.MappingsAsync(client, null, null, 0, 2);
        var second = await _store.MappingsAsync(client, null, null, 2, 2);
        var beyond = await _store.MappingsAsync(client, null, null, 10, 2);
        Assert.Equal((2, 3L, 1, 3L, 0, 3L), (first.Items.Count, first.Total, second.Items.Count, second.Total, beyond.Items.Count, beyond.Total));
        Assert.Empty(first.Items.Select(m => m.ErpCode).Intersect(second.Items.Select(m => m.ErpCode)));
    }

    [Fact]
    public async Task ASale_IsPublishedOnce_AndARefusalBecomesADivergence()
    {
        var calls = 0;
        var status = HttpStatusCode.Created;
        var clients = new ErpClients(
            [new ErpClientOptions { TenantId = Tenant.Value, Adapter = "SAP", BaseUrl = new Uri("https://erp.test/"), DivergenceOwner = "time-integracao" }],
            new StubFactory(_ =>
            {
                calls++;
                return new HttpResponseMessage(status) { Content = new StringContent("{\"error\":\"material bloqueado\"}") };
            }));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);

        var accepted = Sale();
        await SaleCompletedHandler.Handle(accepted, clients, _store, time, default);
        await SaleCompletedHandler.Handle(accepted, clients, _store, time, default); // redelivered by the broker

        Assert.Equal(1, calls);
        Assert.True(await _store.WasPublishedAsync(Tenant, accepted.SaleId));

        status = HttpStatusCode.BadRequest;
        var refused = Sale();
        await SaleCompletedHandler.Handle(refused, clients, _store, time, default);

        Assert.False(await _store.WasPublishedAsync(Tenant, refused.SaleId));
        var divergence = Assert.Single(await _store.OpenDivergencesAsync(Tenant), d => d.Reference == refused.SaleId.ToString());
        Assert.Equal((DivergenceKind.RejectedByErp, "time-integracao"), (divergence.Kind, divergence.Owner));
        Assert.Contains("material bloqueado", divergence.Detail, StringComparison.Ordinal);
    }

    private static SaleCompletedV1 Sale() => new(
        Guid.CreateVersion7(), Tenant.Value, Guid.CreateVersion7(), Guid.CreateVersion7(), new DateOnly(2026, 11, 14), "003", 1, Guid.CreateVersion7(),
        "BRL", 12.90m, 0m, 12.90m, DateTimeOffset.UtcNow,
        [new SaleCompletedV1.Line(1, "7891000100103", 1, 12.90m, 0m, 12.90m)], [new SaleCompletedV1.Tender("cash", 20m, null, null)]);

    private sealed class StubFactory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(respond));

        private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                Task.FromResult(respond(request));
        }
    }
}
