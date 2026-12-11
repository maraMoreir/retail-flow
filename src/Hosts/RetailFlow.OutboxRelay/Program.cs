using RetailFlow.Telemetry;
using RetailFlow.Platform;
using Serilog;

// RetailFlow.OutboxRelay: drains the durable outbox into RabbitMQ.
//
// The outbox itself is Wolverine's (ADR-0003): the Api, the Workers and Fiscal write the
// envelope in the same transaction as the business change. This process owns what is
// left behind - envelopes whose sender died between COMMIT and publish, or that were
// written while the broker was down - so recovery keeps running with a fixed number of
// replicas, independent of how the Api is scaled or redeployed.
//
// It references no module: it moves envelopes, it does not interpret them.
var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddKeyPerFile("/run/secrets", optional: true); // deployed secrets, one file per key (ADR-0039)

builder.Services.AddSerilog(configuration => configuration
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.WithProperty("Application", "RetailFlow.OutboxRelay")
    .WriteTo.Console()
    .WriteTo.Seq(builder.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"), writeToProviders: true); // the same events also leave by OTLP (ADR-0013)

builder.AddRetailFlowTelemetry("RetailFlow.OutboxRelay");

builder.AddRetailFlowInfrastructure(typeof(RetailFlow.Contracts.Notification.NotificationChannel).Assembly);

using var host = builder.Build();
await host.RunAsync();
