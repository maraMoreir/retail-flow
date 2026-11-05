using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Sync;

/// <summary>
/// C4 "Cloud Sync Worker": sends the local outbox to the cloud, through the gateway,
/// oldest first, and confirms rows only on a 2xx. A failure leaves them pending - the
/// next cycle tries again, for as long as the outage lasts.
///
/// Pulling catalog and price deltas and leasing new number ranges join this loop in
/// Fase 2; the push half is what keeps sales from being lost, so it comes first.
/// </summary>
internal sealed partial class CloudSyncWorker(
    LocalOutbox outbox,
    IHttpClientFactory httpClients,
    IOptions<EdgeOptions> options,
    TimeProvider time,
    ILogger<CloudSyncWorker> logger) : BackgroundService
{
    public const string HttpClientName = "gateway";
    public const string SyncPath = "api/edge/v1/sync";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.SyncIntervalSeconds), time);
        do
        {
            await PushOnceAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One cycle. Returns how many rows the cloud confirmed.</summary>
    public async Task<int> PushOnceAsync(CancellationToken cancellationToken = default)
    {
        var batch = await outbox.PendingAsync(options.Value.SyncBatchSize, cancellationToken);
        if (batch.Count == 0) return 0;

        var ids = batch.Select(m => m.Id).ToArray();
        try
        {
            using var response = await httpClients.CreateClient(HttpClientName).PostAsJsonAsync(
                SyncPath,
                batch.Select(m => new { m.Id, m.AggregateId, m.Type, m.Payload, m.TraceParent }),
                cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                await outbox.RecordFailureAsync(ids, $"HTTP {(int)response.StatusCode}", cancellationToken);
                LogRejected(logger, batch.Count, (int)response.StatusCode);
                return 0;
            }

            await outbox.ConfirmAsync(ids, time.GetUtcNow(), cancellationToken);
            return ids.Length;
        }
        catch (HttpRequestException ex)
        {
            // Offline is the normal case this component exists for, not an error.
            await outbox.RecordFailureAsync(ids, ex.Message, cancellationToken);
            LogOffline(logger, batch.Count);
            return 0;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Cloud unreachable; {Count} messages stay in the local outbox")]
    private static partial void LogOffline(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloud rejected {Count} messages with HTTP {Status}; they stay pending")]
    private static partial void LogRejected(ILogger logger, int count, int status);
}
