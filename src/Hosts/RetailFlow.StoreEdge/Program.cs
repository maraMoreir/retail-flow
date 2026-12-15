using Microsoft.Extensions.Options;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.StoreEdge;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Customers;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Fleet;
using RetailFlow.StoreEdge.LocalApi;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Peripherals;
using RetailFlow.StoreEdge.Returns;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Sync;
using RetailFlow.StoreEdge.Tef;
using RetailFlow.StoreEdge.Telemetry;
using RetailFlow.Telemetry;
using Serilog;

// Store Edge: the store's server. Keeps the ERP replica, assembles the sale, issues
// NFC-e, decides contingency and holds everything the cloud has not confirmed yet.
// Worker + Minimal API: the Local API serves the tills, the workers sync with the cloud.
var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddKeyPerFile("/run/secrets", optional: true); // deployed secrets, one file per key (ADR-0039)

builder.Host.UseSerilog((context, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.WithProperty("Application", "RetailFlow.StoreEdge")
    .WriteTo.Console(), writeToProviders: true); // the same events also leave by OTLP (ADR-0013)

// The enrolled identity (ADR-0026) decides which device and store this is: --enroll wrote it
// into the encrypted database. Configuration names them only on a machine not enrolled yet;
// otherwise the Edge would sync, lease numbers and report as a device the cloud never met.
// The SQLCipher key (ADR-0027): from configuration in development, otherwise from the key file
// next to the database, sealed with DPAPI and created on the first start (ADR-0039). Resolved
// once, here, so --enroll, the health check and the database all open the same file.
var keySource = builder.Configuration.GetSection(EdgeOptions.SectionName).Get<EdgeOptions>() ?? new EdgeOptions();
builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    [$"{EdgeOptions.SectionName}:{nameof(EdgeOptions.DatabaseKey)}"] =
        EdgeDatabaseKey.Resolve(keySource.DatabaseKey, keySource.DatabasePath, keySource.DatabaseKeyPath),
});

var configured = builder.Configuration.GetSection(EdgeOptions.SectionName).Get<EdgeOptions>() ?? new EdgeOptions();
if (!string.IsNullOrWhiteSpace(configured.DatabaseKey)
    && await EdgeIdentity.ReadEnrolledAsync(configured.DatabasePath, configured.DatabaseKey) is { } enrolled)
{
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        [$"{EdgeOptions.SectionName}:{nameof(EdgeOptions.DeviceId)}"] = enrolled.Device.ToString(),
        [$"{EdgeOptions.SectionName}:{nameof(EdgeOptions.StoreId)}"] = enrolled.Store.ToString(),
    });
}

builder.Services.Configure<EdgeOptions>(builder.Configuration.GetSection(EdgeOptions.SectionName));

// Telemetry (ADR-0013): OTLP through the gateway with the device token, buffered on disk
// while offline. The store and device are resource attributes on every signal.
var edgeOptions = builder.Configuration.GetSection(EdgeOptions.SectionName).Get<EdgeOptions>() ?? new EdgeOptions();
var telemetry = new EdgeTelemetry
{
    Endpoint = builder.Configuration.GetValue("Telemetry:Export", true) ? new Uri(edgeOptions.GatewayUrl, "otlp/") : null,
    BufferPath = builder.Configuration["Telemetry:BufferPath"] ?? "telemetry-buffer", // not "telemetry": on Windows that is the Telemetry/ source folder
    BufferMaxBytes = builder.Configuration.GetValue("Telemetry:BufferMaxBytes", 200L * 1024 * 1024),
    StoreId = edgeOptions.StoreId,
    DeviceId = edgeOptions.DeviceId,
};
builder.Services.AddSingleton(telemetry);
builder.AddRetailFlowEdgeTelemetry("RetailFlow.StoreEdge", telemetry, sp => sp.GetRequiredService<IHttpClientFactory>().CreateClient(TelemetryClient));
var fiscal = builder.Configuration.GetSection("Fiscal").Get<FiscalSettings>() ?? new FiscalSettings();
builder.Services.AddSingleton(fiscal);
builder.Services.AddSingleton(TimeProvider.System);

// Infrastructure: one encrypted SQLite file; each component brings its own tables.
builder.Services.AddSingleton<IEdgeSchema, OutboxSchema>();
builder.Services.AddSingleton<IEdgeSchema, CashSchema>();
builder.Services.AddSingleton<OperatorRoster>();
builder.Services.AddSingleton<IEdgeSchema, SalesSchema>();
builder.Services.AddSingleton<IEdgeSchema, ReturnsSchema>();
builder.Services.AddSingleton<IEdgeSchema, CustomersSchema>();
builder.Services.AddSingleton<IEdgeSchema, CatalogSchema>();
builder.Services.AddSingleton<IEdgeSchema, FiscalSchema>();
builder.Services.AddSingleton<IEdgeSchema, TefSchema>();
builder.Services.AddSingleton<IEdgeSchema, DeviceSchema>();
builder.Services.AddSingleton(sp =>
{
    var edge = sp.GetRequiredService<IOptions<EdgeOptions>>().Value;
    return new LocalDatabase(edge.DatabasePath, edge.DatabaseKey, sp.GetServices<IEdgeSchema>());
});

// Components.
builder.Services.AddSingleton<LocalOutbox>();
builder.Services.AddSingleton<EdgeCashSessions>();
builder.Services.AddSingleton<EdgeSales>();
builder.Services.AddSingleton<EdgeReturns>();
builder.Services.AddSingleton<EdgeCustomers>();
builder.Services.AddSingleton<EdgeCatalog>();
builder.Services.AddSingleton<EdgeFiscalDocuments>();
builder.Services.AddSingleton<ContingencyController>();
builder.Services.AddSingleton(sp => new NumberRangeStore(sp.GetRequiredService<LocalDatabase>(), sp.GetRequiredService<IOptions<EdgeOptions>>().Value.Device));
// No A1 on a developer machine: a throwaway certificate, so the till works end to end and
// every NFC-e honestly goes to contingency. Never outside Development.
if (builder.Environment.IsDevelopment() && string.IsNullOrEmpty(fiscal.CertificateThumbprint))
{
    builder.Services.AddSingleton<ICertificateSource, DevelopmentCertificate>();
}
else
{
    builder.Services.AddSingleton<ICertificateSource, OsStoreCertificate>();
}
builder.Services.AddSingleton<NfceEmitter>();

var printer = builder.Configuration.GetSection(PrinterSettings.SectionName).Get<PrinterSettings>() ?? new PrinterSettings();
if (!string.IsNullOrWhiteSpace(printer.Address))
{
    builder.Services.AddSingleton(printer);
    builder.Services.AddSingleton<IReceiptPrinter, NetworkReceiptPrinter>();
}

builder.Services.AddSingleton(sp => new ReceiptDesk(
    sp.GetRequiredService<EdgeSales>(), sp.GetRequiredService<EdgeFiscalDocuments>(), sp.GetService<IReceiptPrinter>()));
builder.Services.AddSingleton(sp => new TefOptions(sp.GetRequiredService<IOptions<EdgeOptions>>().Value.TefFloorLimit));
builder.Services.AddSingleton<TefAdapter>();
builder.Services.AddSingleton(TefCompensationSettings.Default);
builder.Services.AddHostedService<TefCompensationWorker>();
// Tef:Simulated approves cards without a concentrator - development and demonstrations only.
if (builder.Configuration.GetValue("Tef:Simulated", false))
{
    builder.Services.AddSingleton<ITefConcentrator, SimulatedConcentrator>();
}
else
{
    builder.Services.AddSingleton<ITefConcentrator, UnconfiguredConcentrator>();
}
builder.Services.AddSingleton<CashDesk>();
builder.Services.AddSingleton<CashDrawer>();
builder.Services.AddSingleton(sp => new DiskSpace(
    new VolumeFreeSpace(sp.GetRequiredService<IOptions<EdgeOptions>>().Value.DatabasePath), new DiskSettings()));
builder.Services.AddSingleton<Checkout>();
builder.Services.AddSingleton<ReturnDesk>();
builder.Services.AddSingleton<ReturnLocks>();
builder.Services.AddSingleton<ExchangeDesk>();
builder.Services.AddSingleton<ReturnCounter>();
builder.Services.AddSingleton<CloudCustomerLookup>();
builder.Services.AddSingleton<CustomerDesk>();
builder.Services.AddSingleton(ReturnSettingsOf(builder.Configuration.GetSection("Returns")));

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

// Fleet (ADR-0025/0026): the device identity, its token, check-in and the update agent.
builder.Services.AddSingleton<EdgeIdentity>();
builder.Services.AddSingleton(builder.Configuration.GetSection("Fleet").Get<FleetSettings>() ?? new FleetSettings());
builder.Services.AddSingleton(builder.Configuration.GetSection("Updates").Get<UpdateSettings>() ?? new UpdateSettings());
builder.Services.AddSingleton<IStagedHealthCheck, ProcessHealthCheck>();
builder.Services.AddSingleton<UpdateAgent>();
builder.Services.AddTransient<DeviceTokenHandler>();
builder.Services.AddHttpClient(UpdateAgent.CloudPackages, client => client.Timeout = TimeSpan.FromMinutes(10));

void Gateway(IServiceProvider sp, HttpClient client)
{
    var edge = sp.GetRequiredService<IOptions<EdgeOptions>>().Value;
    client.BaseAddress = edge.GatewayUrl;
    client.Timeout = TimeSpan.FromSeconds(15);
    client.DefaultRequestHeaders.Add("X-RetailFlow-Contract", edge.ContractVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
    client.DefaultRequestHeaders.Add("X-RetailFlow-Client", FleetAgent.RunningVersion);
}

builder.Services.AddHttpClient(DeviceTokenHandler.AnonymousClient, Gateway);
builder.Services.AddHttpClient(CloudSyncWorker.HttpClientName, Gateway).AddHttpMessageHandler<DeviceTokenHandler>();
builder.Services.AddHttpClient(TelemetryClient, client => client.Timeout = TimeSpan.FromSeconds(10)).AddHttpMessageHandler<DeviceTokenHandler>();
builder.Services.AddSingleton<FleetAgent>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FleetAgent>());

builder.Services.AddSingleton<CloudLink>();
builder.Services.AddSingleton<RetailFlow.StoreEdge.Telemetry.RecentSales>();
builder.Services.AddSingleton<RetailFlow.StoreEdge.Fleet.IEdgeHealthSource, EdgeHealthReader>();
builder.Services.AddSingleton<RetailFlow.StoreEdge.Fleet.IOwedReversals, TefOwedReversals>();
builder.Services.AddSingleton<CloudSyncWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CloudSyncWorker>());
builder.Services.AddSingleton<FiscalTransmissionWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<FiscalTransmissionWorker>());
builder.Services.AddSingleton<ForgottenTills>();
builder.Services.AddSingleton<EndOfDay>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EndOfDay>());

// Retention by category (ADR-0027): each component purges its own tables, on its own rule.
builder.Services.AddSingleton(builder.Configuration.GetSection("Retention").Get<RetentionSettings>() ?? new RetentionSettings());
builder.Services.AddSingleton<OutboxRetention>();
builder.Services.AddSingleton<ISyncHorizon>(sp => sp.GetRequiredService<OutboxRetention>());
builder.Services.AddSingleton<IEdgeRetention>(sp => sp.GetRequiredService<OutboxRetention>());
builder.Services.AddSingleton<IEdgeRetention, FiscalRetention>();
builder.Services.AddSingleton<IEdgeRetention, SalesRetention>();
builder.Services.AddSingleton<IEdgeRetention, CustomerRetention>();
builder.Services.AddSingleton<IEdgeRetention, RetailFlow.StoreEdge.Returns.ReturnsRetention>();
builder.Services.AddSingleton<IEdgeRetention, RetailFlow.StoreEdge.Cashier.CashSessionRetention>();
builder.Services.AddSingleton<RetentionWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RetentionWorker>());
builder.Services.AddHostedService<TelemetryBuffer>();

var app = builder.Build();

await app.Services.GetRequiredService<LocalDatabase>().EnsureCreatedAsync();
await app.Services.GetRequiredService<EdgeCatalog>().LoadAsync();

// Staged-build smoke test (ADR-0025): the update agent runs the new build with this flag
// before activating it. Opening the database under its key and loading the catalog is
// what a broken build would fail at; reaching here means it did not.
if (args.Contains("--health-check"))
{
    return 0;
}

// First run: the technician enrolls the machine with the Admin's one-time token.
// --reenroll does it again on an enrolled machine the cloud no longer knows, keeping its data.
var reenroll = Array.IndexOf(args, "--reenroll");
if ((reenroll >= 0 ? reenroll : Array.IndexOf(args, "--enroll")) is var at and >= 0 && at + 1 < args.Length)
{
    var identity = app.Services.GetRequiredService<EdgeIdentity>();
    var before = await identity.CurrentAsync();
    try
    {
        var device = await identity.EnrollAsync(
            app.Services.GetRequiredService<IHttpClientFactory>().CreateClient(DeviceTokenHandler.AnonymousClient), args[at + 1], replace: reenroll >= 0);
        Console.WriteLine(before is { } b
            ? $"Enrolled again as device {device} (was {b.Device}); local data kept. Restart the Edge."
            : $"Enrolled as device {device}.");
        return 0;
    }
    catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
    {
        await Console.Error.WriteLineAsync(ex.Message);
        return 1;
    }
}

if (app.Services.GetRequiredService<IOptions<EdgeOptions>>().Value.DeviceId == Guid.Empty)
{
    await Console.Error.WriteLineAsync("This Edge is not enrolled. Run it once with --enroll <token> (Admin > Dispositivos).");
    return 2;
}

// The till app (CRONOGRAMA phase 9): static files served by the Edge itself, so the
// operator's browser needs nothing beyond the store's network to keep selling.
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapLocalApi();

await app.RunAsync();
return 0;

internal partial class Program
{
    private const string TelemetryClient = "otlp";

    /// <summary>The network's return policy - the same figures the cloud re-checks with on sync.</summary>
    private static RetailFlow.Returns.ReturnSettings ReturnSettingsOf(IConfiguration section) => new(
        section.GetValue("RegretWindowDays", RetailFlow.Returns.ReturnSettings.Default.RegretWindowDays),
        section.GetValue("ApprovalLimit", RetailFlow.Returns.ReturnSettings.Default.ApprovalLimit));
}
