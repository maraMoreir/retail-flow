using RetailFlow.Telemetry;
using Amazon.Runtime;
using Amazon.S3;
using RetailFlow.Platform.Tenancy;
using RetailFlow.Fiscal.Archive;
using RetailFlow.Fiscal.Host;
using RetailFlow.Platform;
using Serilog;

// RetailFlow.Fiscal: issues the return NF-e, leases fiscal number ranges to the stores,
// reconciles with SEFAZ and archives the XML (object storage, five years).
// NFC-e is NOT issued here - the store issues it locally (Store Edge), online or in
// contingency; the store sends the authorised XML here to be archived.
// Still to land per docs/CRONOGRAMA.md: the SEFAZ reconciliation checks.
var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddKeyPerFile("/run/secrets", optional: true); // deployed secrets, one file per key (ADR-0039)

builder.Host.UseSerilog((context, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.WithProperty("Application", "RetailFlow.Fiscal")
    .WriteTo.Console()
    .SeqIfConfigured(context.Configuration), writeToProviders: true); // the same events also leave by OTLP (ADR-0013)

builder.AddRetailFlowTelemetry("RetailFlow.Fiscal");

builder.AddRetailFlowInfrastructure(
    typeof(ReturnCompletedHandler).Assembly,
    typeof(RetailFlow.Fiscal.FiscalDocumentType).Assembly,
    typeof(RetailFlow.Contracts.Notification.NotificationChannel).Assembly);

builder.AddDeviceAuthentication();
builder.AddAdminAuthentication();

builder.Services.AddHostedService<SefazReconciliationWorker>();

// Number-range leasing: short transactions, one UPDATE ... RETURNING, on the tenant's own connections (ADR-0014).
builder.Services.AddSingleton<NumberRangeAllocator>();

// Five years of XML in S3-compatible object storage (SeaweedFS in dev).
var storage = builder.Configuration.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>() ?? new();
builder.Services.AddSingleton(storage);
builder.Services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client(storage.AccessKey, storage.SecretKey,
    new AmazonS3Config
        {
            ServiceURL = storage.ServiceUrl.ToString(),
            ForcePathStyle = true,
            // Checksums only where S3 requires them: what Cloudflare R2 and SeaweedFS both accept (ADR-0040).
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        }));
builder.Services.AddSingleton<IXmlArchive, S3XmlArchive>();
builder.Services.AddSingleton<FiscalDocumentStore>();
builder.Services.AddSingleton<NfceArchiveIntake>();

// The return NF-e (ADR-0017), from ReturnCompletedV1 on this host's queue (Messaging:ListenQueue).
builder.Services.AddSingleton(builder.Configuration.GetSection(ReturnNfeOptions.SectionName).Get<ReturnNfeOptions>() ?? new());
builder.Services.AddSingleton<ICertificateVault, ConfiguredCertificateVault>();
builder.Services.AddSingleton<ISefazClients, SoapSefazClients>();
builder.Services.AddSingleton<ReturnNfeIssuer>();

// Fixing documents by hand from the back office: DANFE preview, cancellation, inutilização.
builder.Services.AddSingleton(builder.Configuration.GetSection(FiscalAdminOptions.SectionName).Get<FiscalAdminOptions>() ?? new());
builder.Services.AddSingleton<FiscalAdminStore>();
builder.Services.AddSingleton<FiscalAdministration>();

var app = builder.Build();

await app.Services.GetRequiredService<NumberRangeAllocator>().EnsureSchemaAsync();
await app.Services.GetRequiredService<FiscalDocumentStore>().EnsureSchemaAsync();
await app.Services.GetRequiredService<FiscalAdminStore>().EnsureSchemaAsync();

// Row-level security on what this host owns: a connection without app.tenant_id sees nothing (ADR-0014).
await TenantIsolation.EnsureAsync(
    app.Services.GetRequiredService<TenantDatabase>().System, builder.Configuration.GetConnectionString(TenantDatabase.AppConnectionName),
    ["fiscal.documents", "fiscal.inutilizations", "fiscal.number_cursors", "fiscal.number_leases"]);

app.UseAuthentication();
app.UseAuthorization();

app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new() { Predicate = check => check.Tags.Contains("ready") });
app.MapNumberRangeEndpoints();
app.MapNfceArchiveEndpoints();
app.MapFiscalAdminEndpoints();

await app.RunAsync();


// The test host (WebApplicationFactory) needs the entry point to be visible.
public partial class Program;
