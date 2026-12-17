namespace RetailFlow.StoreEdge.Tef;

/// <summary>How long a capture may wait for its sale before it goes back to the customer.</summary>
internal sealed record TefCompensationSettings(TimeSpan AbandonedAfter)
{
    public static readonly TefCompensationSettings Default = new(TimeSpan.FromMinutes(30));
}

/// <summary>
/// ADR-0016's recovery job for step 3, at the store: a card charged and never turned into a
/// sale - the customer gave up, the till died and nobody resent - is refunded instead of
/// left on the customer's statement. It waits one full window after starting before the
/// first pass, so a till resending after this Edge restarts is never beaten to it.
/// </summary>
internal sealed partial class TefCompensationWorker(
    TefAdapter tef, TefCompensationSettings settings, TimeProvider time, ILogger<TefCompensationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(settings.AbandonedAfter, time, stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        do
        {
            try
            {
                var pass = await tef.ReverseAbandonedAsync(settings.AbandonedAfter, stoppingToken);
                if (pass.Reversed > 0) LogReversed(logger, pass.Reversed);
                if (pass.Owed > 0) LogOwed(logger, pass.Owed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reversed {Count} card charge(s) no sale took (ADR-0016)")]
    private static partial void LogReversed(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} abandoned card charge(s) could not be reversed yet; owed to the customer, retried")]
    private static partial void LogOwed(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Card charge compensation pass failed; retried in a minute")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
