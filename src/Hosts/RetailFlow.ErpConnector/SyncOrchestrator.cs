using RetailFlow.ErpIntegration.Capabilities;
using RetailFlow.ErpIntegration.Ports;

namespace RetailFlow.ErpConnector;

/// <summary>
/// Schedules sync cycles per client and per entity, and (Fase 4) reacts to sale events
/// from RabbitMQ. Pipelines are resolved once, here, at startup - a capability that
/// disagrees with its adapter stops the process before the first cycle.
/// </summary>
internal sealed partial class SyncOrchestrator(IEnumerable<IErpAdapter> adapters, ILogger<SyncOrchestrator> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    private readonly IReadOnlyList<SyncPipeline> _pipelines = [.. adapters.Select(CapabilityResolver.Resolve)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var pipeline in _pipelines)
        {
            var steps = string.Join(", ", pipeline.Steps.Select(s => $"{s.Entity}:{s.Mode}"));
            LogPipeline(logger, pipeline.Adapter, steps, pipeline.PublishesSales);
        }

        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            // Cycles run once adapters talk to real ERPs (Fase 4).
            LogCycle(logger, _pipelines.Count);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "ERP pipeline {Adapter}: [{Steps}], publishes sales: {PublishesSales}")]
    private static partial void LogPipeline(ILogger logger, string adapter, string steps, bool publishesSales);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sync cycle for {Count} pipelines (adapters not connected yet)")]
    private static partial void LogCycle(ILogger logger, int count);
}
