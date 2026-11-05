namespace RetailFlow.StoreEdge.Telemetry;

/// <summary>
/// C4 "Telemetry Buffer": accumulates telemetry while the store is offline and sends it
/// by OTLP, through the gateway, when the link returns. Without it the hours a store
/// spends offline - the hours most worth looking at - are exactly the ones missing from
/// the dashboards. Skeleton: the OTLP exporter and the bounded buffer land in Fase 5.
/// </summary>
internal sealed partial class TelemetryBuffer(ILogger<TelemetryBuffer> logger) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(logger);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Telemetry buffer started (OTLP export not implemented yet)")]
    private static partial void LogStarted(ILogger logger);
}
