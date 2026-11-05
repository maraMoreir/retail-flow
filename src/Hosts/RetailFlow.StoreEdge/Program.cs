using Microsoft.Extensions.Options;
using RetailFlow.StoreEdge;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.LocalApi;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Sync;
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
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => new LocalDatabase(sp.GetRequiredService<IOptions<EdgeOptions>>().Value.Database));
builder.Services.AddSingleton<LocalOutbox>();
builder.Services.AddSingleton<ContingencyController>();
builder.Services.AddSingleton<ICatalogPriceReplica, InMemoryCatalogPriceReplica>();
builder.Services.AddSingleton<CashierSessionService>();

builder.Services.AddHttpClient(CloudSyncWorker.HttpClientName, (sp, client) =>
{
    var edge = sp.GetRequiredService<IOptions<EdgeOptions>>().Value;
    client.BaseAddress = edge.GatewayUrl;
    client.DefaultRequestHeaders.Add("X-RetailFlow-Contract", edge.ContractVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
    client.DefaultRequestHeaders.Add("X-RetailFlow-Client", typeof(Program).Assembly.GetName().Version?.ToString() ?? "0");
});
builder.Services.AddHostedService<CloudSyncWorker>();
builder.Services.AddHostedService<TelemetryBuffer>();

// Wired once the device is enrolled and has its DeviceId, certificate and concentrator
// (Fase 2): NumberRangeStore, CertificateStoreSigner, TefAdapter, NfceEmitter,
// SaleSessionService.

var app = builder.Build();

await app.Services.GetRequiredService<LocalDatabase>().EnsureCreatedAsync();

app.MapLocalApi();

app.Run();

// Exposed for tests that boot the edge in-process.
public partial class Program;
