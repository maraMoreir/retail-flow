using Serilog;

// Store Edge: runs inside the store. Local queue, catalog/price replica, NFC-e emission and contingency, cash session.
// Skeleton: the host starts and logs. Behaviour lands per docs/CRONOGRAMA.md.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSerilog(cfg => cfg.ReadFrom.Configuration(builder.Configuration).WriteTo.Console());

using var host = builder.Build();
Log.Information("RetailFlow.StoreEdge starting");
await host.RunAsync();
