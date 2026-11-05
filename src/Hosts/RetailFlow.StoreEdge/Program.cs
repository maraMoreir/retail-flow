using Microsoft.Extensions.Options;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.StoreEdge;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.LocalApi;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Sync;
using RetailFlow.StoreEdge.Tef;
using RetailFlow.StoreEdge.Telemetry;
using Serilog;

// Store Edge: the store's server. Keeps the ERP replica, assembles the sale, issues
// NFC-e, decides contingency and holds everything the cloud has not confirmed yet.
// Worker + Minimal API: the Local API serves the tills, the workers sync with the cloud.
var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.WithProperty("Application", "RetailFlow.StoreEdge")
    .WriteTo.Console());

builder.Services.Configure<EdgeOptions>(builder.Configuration.GetSection(EdgeOptions.SectionName));
var fiscal = builder.Configuration.GetSection("Fiscal").Get<FiscalSettings>() ?? new FiscalSettings();
builder.Services.AddSingleton(fiscal);
builder.Services.AddSingleton(TimeProvider.System);

// Infrastructure: one encrypted SQLite file; each component brings its own tables.
builder.Services.AddSingleton<IEdgeSchema, OutboxSchema>();
builder.Services.AddSingleton<IEdgeSchema, CashSchema>();
builder.Services.AddSingleton<IEdgeSchema, SalesSchema>();
builder.Services.AddSingleton<IEdgeSchema, CatalogSchema>();
builder.Services.AddSingleton<IEdgeSchema, FiscalSchema>();
builder.Services.AddSingleton<IEdgeSchema, TefSchema>();
builder.Services.AddSingleton(sp =>
{
    var edge = sp.GetRequiredService<IOptions<EdgeOptions>>().Value;
    return new LocalDatabase(edge.DatabasePath, edge.DatabaseKey, sp.GetServices<IEdgeSchema>());
});

// Components.
builder.Services.AddSingleton<LocalOutbox>();
builder.Services.AddSingleton<EdgeCashSessions>();
builder.Services.AddSingleton<EdgeSales>();
builder.Services.AddSingleton<EdgeCatalog>();
builder.Services.AddSingleton<EdgeFiscalDocuments>();
builder.Services.AddSingleton<ContingencyController>();
builder.Services.AddSingleton(sp => new NumberRangeStore(sp.GetRequiredService<LocalDatabase>(), sp.GetRequiredService<IOptions<EdgeOptions>>().Value.Device));
builder.Services.AddSingleton<ICertificateSource, OsStoreCertificate>();
builder.Services.AddSingleton<NfceEmitter>();
builder.Services.AddSingleton(sp => new TefOptions(sp.GetRequiredService<IOptions<EdgeOptions>>().Value.TefFloorLimit));
builder.Services.AddSingleton<TefAdapter>();
builder.Services.AddSingleton<ITefConcentrator, UnconfiguredConcentrator>();
builder.Services.AddSingleton<CashDesk>();
builder.Services.AddSingleton<Checkout>();

// SEFAZ: short timeout (ADR-0006) - past it the document goes to contingency.
builder.Services.AddHttpClient<ISefazClient, SefazSoapClient>((http, sp) =>
{
    http.Timeout = TimeSpan.FromSeconds(fiscal.SefazTimeoutSeconds);
    return new SefazSoapClient(http, SefazEndpoints.SaoPauloNfceHomologation, fiscal.StateCode, fiscal.Environment);
}).ConfigurePrimaryHttpMessageHandler(sp =>
{
    var handler = new HttpClientHandler();
    if (!string.IsNullOrEmpty(fiscal.CertificateThumbprint))
    {
        handler.ClientCertificates.Add(sp.GetRequiredService<ICertificateSource>().Certificate()); // mutual TLS with the A1
    }

    return handler;
});

builder.Services.AddHttpClient(CloudSyncWorker.HttpClientName, (sp, client) =>
{
    var edge = sp.GetRequiredService<IOptions<EdgeOptions>>().Value;
    client.BaseAddress = edge.GatewayUrl;
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.Add("X-RetailFlow-Contract", edge.ContractVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
    client.DefaultRequestHeaders.Add("X-RetailFlow-Client", typeof(Program).Assembly.GetName().Version?.ToString() ?? "0");
});

builder.Services.AddSingleton<CloudSyncWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CloudSyncWorker>());
builder.Services.AddSingleton<FiscalTransmissionWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FiscalTransmissionWorker>());
builder.Services.AddHostedService<TelemetryBuffer>();

var app = builder.Build();

await app.Services.GetRequiredService<LocalDatabase>().EnsureCreatedAsync();
await app.Services.GetRequiredService<EdgeCatalog>().LoadAsync();

app.MapLocalApi();

await app.RunAsync();
