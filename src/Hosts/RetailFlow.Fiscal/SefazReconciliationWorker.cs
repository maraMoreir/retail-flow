namespace RetailFlow.Fiscal.Host;

/// <summary>
/// Confronts what the stores reported with what SEFAZ authorized: documents issued in
/// contingency still waiting for transmission, gaps in the numbering that need an
/// inutilização, and authorizations whose XML never reached the archive.
/// Skeleton: the loop runs and logs; the checks land in Fase 2.
/// </summary>
internal sealed partial class SefazReconciliationWorker(ILogger<SefazReconciliationWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            LogCycle(logger);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "SEFAZ reconciliation cycle (no checks implemented yet)")]
    private static partial void LogCycle(ILogger logger);
}
