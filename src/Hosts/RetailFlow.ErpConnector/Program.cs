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
builder.Services.AddSingleton(sp => new ErpStore(
    Npgsql.NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Postgres")!), sp.GetRequiredService<TimeProvider>()));
builder.Services.AddHttpClient();
builder.Services.AddSingleton(sp => new ErpClients(
    builder.Configuration.GetSection("Erp:Clients").Get<List<ErpClientOptions>>() ?? [], sp.GetRequiredService<IHttpClientFactory>()));
builder.Services.AddSingleton<SyncOrchestrator>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SyncOrchestrator>());

var app = builder.Build();

await app.Services.GetRequiredService<ErpStore>().EnsureSchemaAsync();

app.MapGet("/health/live", () => Results.Ok());

// PushEndpointStrategy's door: ERPs that push (Sankhya prices) deliver here, already in
// canonical form; the next cycle drains what arrived.
app.MapPost("/erp/v1/push/{tenant:guid}/prices", (Guid tenant, IReadOnlyList<PriceEntry> prices, ErpClients clients) =>
{
    if (clients.For(TenantId.From(tenant))?.Adapter is not SankhyaAdapter pushing) return Results.NotFound();
    pushing.Receive(prices);
    return Results.Accepted(value: new { received = prices.Count });
});

app.Run();
