using RetailFlow.Telemetry;
using RetailFlow.ErpConnector;
using RetailFlow.ErpConnector.Adapters;
using RetailFlow.ErpConnector.Storage;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.Platform;
using RetailFlow.SharedKernel.Identity;
using Serilog;

// ERP Connector: anticorruption layer organised by capability (ADR-0024). Capability
// resolution, canonical model, one adapter per ERP, De-Para, reconciliation and the
// divergence queue. ASP.NET Core + Worker: the push endpoint is HTTP, the orchestrator
// is a background service, sales arrive from RabbitMQ.
var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddKeyPerFile("/run/secrets", optional: true); // deployed secrets, one file per key (ADR-0039)

builder.Host.UseSerilog((context, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.WithProperty("Application", "RetailFlow.ErpConnector")
    .WriteTo.Console()
    .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"), writeToProviders: true); // the same events also leave by OTLP (ADR-0013)

builder.AddRetailFlowTelemetry("RetailFlow.ErpConnector");

// Messaging: its own queue on the integration exchange (SaleCompletedV1 in), and the
// durable outbox for what it publishes (CatalogChangedV1 out).
builder.AddRetailFlowInfrastructure(typeof(Program).Assembly, typeof(RetailFlow.Contracts.Sales.SaleCompletedV1).Assembly);

builder.Services.Configure<SyncOptions>(builder.Configuration.GetSection("Sync"));
builder.Services.AddSingleton<ErpStore>(); // on the tenant's connections (ADR-0014)
builder.Services.AddHttpClient();
builder.Services.AddSingleton(sp => new ErpClients(
    builder.Configuration.GetSection("Erp:Clients").Get<List<ErpClientOptions>>() ?? [], sp.GetRequiredService<IHttpClientFactory>()));
builder.Services.AddSingleton<SyncOrchestrator>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncOrchestrator>());

var app = builder.Build();

await app.Services.GetRequiredService<ErpStore>().EnsureSchemaAsync();
await RetailFlow.Platform.Tenancy.TenantIsolation.EnsureAsync(
    app.Services.GetRequiredService<RetailFlow.Platform.Tenancy.TenantDatabase>().System,
    builder.Configuration.GetConnectionString(RetailFlow.Platform.Tenancy.TenantDatabase.AppConnectionName),
    ["erp_integration.divergences", "erp_integration.mappings", "erp_integration.published_sales", "erp_integration.watermarks"]);

// The back office names the tenant in the query; the Gateway, which read the token, names it
// in a header. They must agree, and a back-office call without the header did not come
// through the Gateway - refused (ADR-0014).
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    if (path.StartsWithSegments("/erp/v1/divergences") || path.StartsWithSegments("/erp/v1/integration"))
    {
        var header = context.Request.Headers["X-RetailFlow-Tenant"].ToString();
        var query = context.Request.Query["tenant"].ToString();
        if (!Guid.TryParse(header, out var stamped) || !Guid.TryParse(query, out var asked) || stamped != asked)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { title = "tenancy.unknown", status = 403, detail = "The tenant must come from the Gateway and match the request." });
            return;
        }
    }

    await next(context);
});

app.MapGet("/health/live", () => Results.Ok());

// PushEndpointStrategy's door: ERPs that push (Sankhya prices) deliver here, already in
// canonical form; the next cycle drains what arrived.
app.MapPost("/erp/v1/push/{tenant:guid}/prices", (Guid tenant, IReadOnlyList<PriceEntry> prices, ErpClients clients) =>
{
    if (clients.For(TenantId.From(tenant))?.Adapter is not SankhyaAdapter pushing) return Results.NotFound();
    pushing.Receive(prices);
    return Results.Accepted(value: new { received = prices.Count });
});

// The divergence queue for the Admin (through the gateway's admin-only /erp route): what
// the ERP refused or the daily reconciliation found, each with an owner and a deadline.
app.MapGet("/erp/v1/divergences", async (Guid tenant, ErpStore store, CancellationToken ct) =>
    (await store.OpenDivergencesAsync(TenantId.From(tenant), ct)).Select(d => new
    {
        d.Id, Kind = d.Kind.ToString(), d.Reference, d.Detail, d.Owner, d.DueAt,
    }));

app.MapPost("/erp/v1/divergences/{id:guid}/resolve", async (Guid id, Guid tenant, ResolveDivergence body, ErpStore store, CancellationToken ct) =>
    string.IsNullOrWhiteSpace(body.Resolution)
        ? Results.Problem(statusCode: 400, title: "divergences.resolution_required")
        : await store.ResolveDivergenceAsync(TenantId.From(tenant), id, body.ResolvedBy ?? "admin", body.Resolution, ct)
            ? Results.NoContent()
            : Results.NotFound());

// The integration screen (through the gateway's admin-only /erp route): what each ERP
// declares, the pipeline resolved from it, how far each entity has read, the De-Para and
// the last cycle - plus "run a cycle now" for when someone just fixed something in the ERP.
app.MapGet("/erp/v1/integration", async (Guid tenant, ErpClients clients, ErpStore store, SyncOrchestrator sync, TimeProvider time, CancellationToken ct) =>
{
    var client = clients.For(TenantId.From(tenant));
    if (client is null) return Results.Ok(new { configured = false });

    var caps = client.Adapter.Capabilities;
    var watermarks = await store.WatermarksAsync(client.Tenant, ct);
    var counts = await store.MappingCountsAsync(client.Tenant, ct);
    var today = DateOnly.FromDateTime(time.GetLocalNow().Date);
    return Results.Ok(new
    {
        configured = true,
        adapter = client.Adapter.Name,
        capabilities = new
        {
            catalog = caps.Catalog.ToString(), pricing = caps.Pricing.ToString(), caps.PricingBundledWithCatalog,
            stock = caps.Stock.ToString(), customers = caps.Customers.ToString(), caps.PublishesSales,
        },
        steps = client.Pipeline.Steps.Select(s => new { entity = s.Entity.ToString(), mode = s.Mode.ToString() }),
        watermarks = watermarks.Select(w => new { w.Entity, w.Watermark, w.UpdatedAt }),
        mappings = counts,
        lastRun = sync.LastRun(client.Tenant),
        running = sync.Running,
        publishedToday = (await store.PublishedOnAsync(client.Tenant, today, ct)).Count,
        client.DivergenceOwner,
    });
});

app.MapGet("/erp/v1/integration/mappings", async (Guid tenant, string? entity, string? q, int? page, int? pageSize, ErpStore store, CancellationToken ct) =>
{
    var size = Math.Clamp(pageSize ?? 20, 1, 100);
    var number = Math.Max(1, page ?? 1);
    var (items, total) = await store.MappingsAsync(TenantId.From(tenant), string.IsNullOrWhiteSpace(entity) ? null : entity,
        string.IsNullOrWhiteSpace(q) ? null : q.Trim(), (number - 1) * size, size, ct);
    return new { page = number, pageSize = size, total, items = items.Select(m => new { m.Entity, m.ErpCode, m.InternalId, m.CreatedAt }) };
});

app.MapPost("/erp/v1/integration/cycle", async (Guid tenant, ErpClients clients, SyncOrchestrator sync, CancellationToken ct) =>
{
    var client = clients.For(TenantId.From(tenant));
    if (client is null) return Results.NotFound();
    if (sync.Running) return Results.Problem(statusCode: 409, title: "erp.cycle_running");
    await sync.RunClientAsync(client, ct);
    return Results.Ok(sync.LastRun(client.Tenant));
});

app.Run();

internal sealed record ResolveDivergence(string Resolution, string? ResolvedBy);
