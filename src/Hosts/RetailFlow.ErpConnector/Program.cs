using Serilog;

// ERP Connector: anticorruption layer. Capability resolution, canonical model, one adapter per ERP, De-Para, reconciliation.
// Skeleton: the host starts and logs. Behaviour lands per docs/CRONOGRAMA.md.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSerilog(cfg => cfg.ReadFrom.Configuration(builder.Configuration).WriteTo.Console());

using var host = builder.Build();
Log.Information("RetailFlow.ErpConnector starting");
await host.RunAsync();
