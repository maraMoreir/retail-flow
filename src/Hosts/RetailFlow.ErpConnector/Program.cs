using RetailFlow.ErpConnector;
using RetailFlow.ErpConnector.Adapters;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Ports;
using Serilog;

// ERP Connector: anticorruption layer organised by capability (ADR-0024). Capability
// resolution, canonical model, one adapter per ERP, De-Para, reconciliation and the
// divergence queue. ASP.NET Core + Worker: the push endpoint is HTTP, the orchestrator
// is a background service.
var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, configuration) => configuration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.WithProperty("Application", "RetailFlow.ErpConnector")
    .WriteTo.Console()
    .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"));

builder.Services.AddSingleton<IErpAdapter, SapAdapter>();
builder.Services.AddSingleton<IErpAdapter, ProtheusAdapter>();
builder.Services.AddSingleton<IErpAdapter, SankhyaAdapter>();
builder.Services.AddHostedService<SyncOrchestrator>();

var app = builder.Build();

app.MapGet("/health/live", () => Results.Ok());

// PushEndpointStrategy's door: ERPs that push (Sankhya prices) deliver here. 501 until
// Fase 4 - accepting and dropping a price change would be worse than refusing it.
app.MapPost("/erp/v1/push/{entity}", (SyncEntity entity) => Results.StatusCode(StatusCodes.Status501NotImplemented));

app.Run();
