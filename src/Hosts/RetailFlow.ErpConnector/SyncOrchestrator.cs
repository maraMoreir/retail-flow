using Microsoft.Extensions.Options;
using RetailFlow.ErpConnector.Storage;
using RetailFlow.ErpConnector.Sync;
using RetailFlow.ErpIntegration.Mapping;
using RetailFlow.ErpIntegration.Ports;
using RetailFlow.ErpIntegration.Reconciliation;
using RetailFlow.ErpIntegration.Strategies;
using RetailFlow.SharedKernel.Identity;
using Wolverine;

namespace RetailFlow.ErpConnector;

public sealed class SyncOptions
{
    public int IntervalSeconds { get; init; } = 300;

    /// <summary>Local hour the daily reconciliation runs for the previous business day.</summary>
    public int ReconciliationHour { get; init; } = 6;
}

/// <summary>
/// Schedules sync cycles per client and entity (C4 "Sync Orchestrator"), and the daily
/// reconciliation. Pipelines were resolved when the clients were built - here they only run.
/// </summary>
internal sealed partial class SyncOrchestrator(
    ErpClients clients,
    ErpStore store,
    IServiceScopeFactory scopes,
    IOptions<SyncOptions> options,
    TimeProvider time,
    ILogger<SyncOrchestrator> logger) : BackgroundService
{
    private DateOnly _lastReconciled;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var client in clients.All)
        {
            var steps = string.Join(", ", client.Pipeline.Steps.Select(s => $"{s.Entity}:{s.Mode}"));
            LogPipeline(logger, client.Adapter.Name, steps);
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.IntervalSeconds), time);
        do
        {
            await RunCycleAsync(stoppingToken);
            await ReconcileIfDueAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RunCycleAsync(CancellationToken cancellationToken = default)
    {
        foreach (var client in clients.All)
        {
            await using var scope = scopes.CreateAsyncScope();
            var sinks = new EventSinks(scope.ServiceProvider.GetRequiredService<IMessageBus>(), store, client.Adapter.Name, time);
            var results = await new PipelineRunner(store).RunAsync(client.Tenant, client.Adapter, client.Pipeline, sinks.For(), cancellationToken);
            foreach (var (step, outcome, error) in results)
            {
                var entity = step.Entity.ToString();
                if (error is null) LogStep(logger, client.Adapter.Name, entity, outcome!.Items);
                else LogStepFailed(logger, error, client.Adapter.Name, entity);
            }
        }
    }

    /// <summary>
    /// Confronts what was published with what each ERP registered for yesterday. Trickle
    /// publishing is fast and loses the odd record; this is the net under it.
    /// </summary>
    public async Task ReconcileAsync(DateOnly businessDate, CancellationToken cancellationToken = default)
    {
        foreach (var client in clients.All)
        {
            if (client.Adapter is not ISalesRegistry registry) continue;
            var report = ReconciliationReport.Compare(
                client.Tenant, BusinessDate.From(businessDate),
                await store.PublishedOnAsync(client.Tenant, businessDate, cancellationToken),
                await registry.RegisteredSalesAsync(businessDate, cancellationToken));
            await store.EnqueueAsync(report.ToDivergences(client.DivergenceOwner, time.GetUtcNow()), cancellationToken);
            LogReconciled(logger, client.Adapter.Name, businessDate, report.MissingInErp.Count, report.UnknownToPdv.Count);
        }
    }

    private async Task ReconcileIfDueAsync(CancellationToken cancellationToken)
    {
        var now = time.GetLocalNow();
        var yesterday = DateOnly.FromDateTime(now.Date.AddDays(-1));
        if (now.Hour < options.Value.ReconciliationHour || _lastReconciled >= yesterday) return;

        try
        {
            await ReconcileAsync(yesterday, cancellationToken);
            _lastReconciled = yesterday;
        }
        catch (HttpRequestException ex)
        {
            var day = yesterday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            LogStepFailed(logger, ex, "reconciliation", day);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "ERP pipeline {Adapter}: [{Steps}]")]
    private static partial void LogPipeline(ILogger logger, string adapter, string steps);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Adapter} {Entity}: {Items} items")]
    private static partial void LogStep(ILogger logger, string adapter, string entity, int items);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Adapter} {Entity} failed; next cycle retries from the watermark")]
    private static partial void LogStepFailed(ILogger logger, Exception ex, string adapter, string entity);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Adapter} reconciliation {Day}: {Missing} missing in ERP, {Unknown} unknown to the POS")]
    private static partial void LogReconciled(ILogger logger, string adapter, DateOnly day, int missing, int unknown);
}
