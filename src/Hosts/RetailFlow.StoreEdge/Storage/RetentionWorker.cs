namespace RetailFlow.StoreEdge.Storage;

/// <summary>
/// Runs every category's retention, hourly. Each category is on its own: one that fails
/// is logged and retried next hour, and the others still run - "vários jobs de expurgo,
/// cada um podendo falhar de um jeito" (ADR-0027) is handled by not letting them share a
/// fate. An alert is logged as a warning for the fleet's telemetry to pick up.
/// </summary>
internal sealed partial class RetentionWorker(
    IEnumerable<IEdgeRetention> categories,
    ISyncHorizon horizon,
    TimeProvider time,
    ILogger<RetentionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), time);
        do
        {
            await RunOnceAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task<IReadOnlyDictionary<string, RetentionResult>> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var clock = new RetentionClock(now, await horizon.OldestUnsettledAsync(cancellationToken) ?? now);
        var results = new Dictionary<string, RetentionResult>();
        foreach (var category in categories)
        {
            try
            {
                var result = await category.ApplyAsync(clock, cancellationToken);
                results[category.Category] = result;
                if (result.Purged > 0) LogPurged(logger, category.Category, result.Purged);
                if (result.Alert is { } alert) LogAlert(logger, category.Category, alert);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, category.Category, ex);
            }
        }

        return results;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Retention {Category}: {Purged} row(s) left the store")]
    private static partial void LogPurged(ILogger logger, string category, int purged);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention {Category}: {Alert}")]
    private static partial void LogAlert(ILogger logger, string category, string alert);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Retention {Category} failed; retried next hour")]
    private static partial void LogFailed(ILogger logger, string category, Exception exception);
}
