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
    .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"));

builder.AddRetailFlowInfrastructure(
    typeof(RetailFlow.Fiscal.FiscalDocumentType).Assembly,
    typeof(RetailFlow.Contracts.Notification.NotificationChannel).Assembly);

builder.Services.AddHostedService<SefazReconciliationWorker>();

var app = builder.Build();

app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new() { Predicate = check => check.Tags.Contains("ready") });
app.MapNumberRangeEndpoints();

app.Run();
