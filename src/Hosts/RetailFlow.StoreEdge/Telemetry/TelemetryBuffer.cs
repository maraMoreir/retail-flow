using RetailFlow.Telemetry;

namespace RetailFlow.StoreEdge.Telemetry;

/// <summary>
/// C4 "Telemetry Buffer" (ADR-0013). While the store is offline the OTLP exporter cannot
/// deliver, and the OpenTelemetry SDK's persistent retry writes each batch to disk and
/// resends it when the gateway answers again - the hours a store spends offline are the
/// ones most worth looking at, and they must not be the ones missing.
/// <para>
/// What the SDK does not do is bound that folder. This does: past the cap the oldest
/// batches go first. A store that has been offline for a week keeps its most recent
/// telemetry and never fills the disk the sales database lives on.
/// </para>
/// </summary>
internal sealed partial class TelemetryBuffer(EdgeTelemetry settings, TimeProvider time, ILogger<TelemetryBuffer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        do
        {
            var dropped = Trim();
            if (dropped > 0) LogDropped(logger, dropped, settings.BufferMaxBytes);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Deletes the oldest buffered batches until the folder fits the cap. Returns how many went.</summary>
    public int Trim()
    {
        if (!Directory.Exists(settings.BufferPath)) return 0;
        var files = new DirectoryInfo(settings.BufferPath).EnumerateFiles("*", SearchOption.AllDirectories)
            .OrderBy(f => f.LastWriteTimeUtc)
            .ToList();
        var total = files.Sum(f => f.Length);
        var dropped = 0;
        foreach (var file in files)
        {
            if (total <= settings.BufferMaxBytes) break;
            try
            {
                var length = file.Length;
                file.Delete();
                total -= length;
                dropped++;
            }
            catch (IOException)
            {
                // the exporter holds it right now (sending or writing); next pass
            }
        }

        return dropped;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Telemetry buffer over {MaxBytes} bytes: dropped the {Count} oldest batches")]
    private static partial void LogDropped(ILogger logger, int count, long maxBytes);
}
