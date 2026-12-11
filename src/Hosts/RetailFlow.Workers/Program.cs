using RetailFlow.Telemetry;
using RetailFlow.Platform;
using Serilog;

Log.Logger = new LoggerConfiguration()
    .WriteTo.Console()
    .CreateBootstrapLogger();

try
{
    var builder = Host.CreateApplicationBuilder(args);
    builder.Configuration.AddKeyPerFile("/run/secrets", optional: true); // deployed secrets, one file per key (ADR-0039)

    builder.Services.AddSerilog((services, configuration) => configuration
        .ReadFrom.Configuration(builder.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .Enrich.WithMachineName()
        .Enrich.WithThreadId()
        .Enrich.WithProperty("Application", "RetailFlow.Workers")
        .Enrich.WithProperty("Environment", builder.Environment.EnvironmentName)
        .WriteTo.Console()
        .WriteTo.Seq(builder.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"), writeToProviders: true); // the same events also leave by OTLP (ADR-0013)

    builder.AddRetailFlowTelemetry("RetailFlow.Workers");

    // Same infrastructure wiring as RetailFlow.Api: Postgres, the Wolverine bus
    // (RabbitMQ transport + transactional outbox/inbox), Redis, health checks.
    // Wolverine registers its own IHostedService to listen on the configured
    // RabbitMQ queues, which is what actually keeps this process alive and busy -
    // there is deliberately no hand-rolled BackgroundService here. Consumers for
    // Inventory/Notification/Reporting/Audit land in RetailFlow.Contracts as
    // those bounded contexts are implemented; Wolverine picks them up automatically
    // via the assembly scan configured in RetailFlow.Platform.
    builder.AddRetailFlowInfrastructure(
        typeof(RetailFlow.Sales.Sale).Assembly,
        typeof(RetailFlow.StockLedger.InventoryReservationLine).Assembly,
        typeof(RetailFlow.Contracts.Notification.NotificationChannel).Assembly);

    var host = builder.Build();
    host.Run();
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    Log.Fatal(ex, "RetailFlow.Workers terminated unexpectedly during startup");
    throw;
}
finally
{
    Log.CloseAndFlush();
}
