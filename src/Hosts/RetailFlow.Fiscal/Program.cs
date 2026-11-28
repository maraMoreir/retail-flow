using RetailFlow.Telemetry;
using Amazon.S3;
using Npgsql;
using RetailFlow.Fiscal.Archive;
using RetailFlow.Fiscal.Host;
using RetailFlow.Platform;
using Serilog;

// RetailFlow.Fiscal: issues return NF-e, leases fiscal number ranges to the stores,
// reconciles with SEFAZ and archives the XML (object storage, five years).
// NFC-e is NOT issued here - the store issues it locally (Store Edge), online or in
// contingency. Skeleton: the host starts, exposes health and runs its workers.
// Behaviour lands per docs/CRONOGRAMA.md.
var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.WithProperty("Application", "RetailFlow.Fiscal")
    .WriteTo.Console()
    .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"), writeToProviders: true); // the same events also leave by OTLP (ADR-0013)

builder.AddRetailFlowTelemetry("RetailFlow.Fiscal");

builder.AddRetailFlowInfrastructure(
    typeof(RetailFlow.Fiscal.FiscalDocumentType).Assembly,
    typeof(RetailFlow.Contracts.Notification.NotificationChannel).Assembly);

builder.Services.AddHostedService<SefazReconciliationWorker>();

// Number-range leasing on its own data source: short transactions, one UPDATE ... RETURNING.
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Postgres")!));
builder.Services.AddSingleton<NumberRangeAllocator>();

// Five years of XML in S3-compatible object storage (SeaweedFS in dev).
var storage = builder.Configuration.GetSection(ObjectStorageOptions.SectionName).Get<ObjectStorageOptions>() ?? new();
builder.Services.AddSingleton(storage);
builder.Services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client(storage.AccessKey, storage.SecretKey,
    new AmazonS3Config { ServiceURL = storage.ServiceUrl.ToString(), ForcePathStyle = true }));
builder.Services.AddSingleton<IXmlArchive, S3XmlArchive>();
builder.Services.AddSingleton<FiscalDocumentStore>();
builder.Services.AddSingleton<NfceArchiveIntake>();

var app = builder.Build();

await app.Services.GetRequiredService<NumberRangeAllocator>().EnsureSchemaAsync();
await app.Services.GetRequiredService<FiscalDocumentStore>().EnsureSchemaAsync();

app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new() { Predicate = check => check.Tags.Contains("ready") });
app.MapNumberRangeEndpoints();
app.MapNfceArchiveEndpoints();

await app.RunAsync();

