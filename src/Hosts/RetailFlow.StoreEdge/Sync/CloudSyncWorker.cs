using RetailFlow.Telemetry;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Options;
using RetailFlow.Coordination.Partitioning;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Outbox;

namespace RetailFlow.StoreEdge.Sync;

/// <summary>Per-message verdict from the cloud's sync endpoint.</summary>
internal sealed record SyncResult(long Id, int Status, string? Detail);

internal sealed record SyncResponse(IReadOnlyList<SyncResult> Results);

internal sealed record ArchivedAnswer(string XmlUri);

internal sealed record LeasedRange(Guid DeviceId, int Model, int Series, long Start, long End);

/// <summary>
/// C4 "Cloud Sync Worker" - the only component that knows whether there is a network
/// (ADR-0029). Each cycle, independently, so one failing does not stop the others:
/// <list type="number">
/// <item>push the local outbox, oldest first; a message leaves the pending set only when
/// the cloud gave a verdict for it - accepted, already there, or rejected for a business
/// reason (kept, flagged, never silently dropped);</item>
/// <item>pull the catalog and price delta since the last watermark;</item>
/// <item>lease more NFC-e numbers before the local range runs out;</item>
/// <item>hand every authorised NFC-e to the cloud's five-year archive;</item>
/// <item>every few minutes, the roster of who may work the tills (ADR-0038).</item>
/// </list>
/// </summary>
internal sealed partial class CloudSyncWorker(
    LocalOutbox outbox,
    EdgeCatalog catalog,
    NumberRangeStore numbers,
    EdgeFiscalDocuments documents,
    FiscalSettings fiscal,
    IHttpClientFactory httpClients,
    IOptions<EdgeOptions> options,
    TimeProvider time,
    ILogger<CloudSyncWorker> logger,
    CloudLink? link = null,
    OperatorRoster? operators = null) : BackgroundService
{
    private readonly CloudLink _link = link ?? new CloudLink(time);
    private DateTimeOffset _rosterDue = DateTimeOffset.MinValue;

    public const string OperatorsPath = "api/edge/v1/operators";
    public static readonly TimeSpan RosterEvery = TimeSpan.FromMinutes(5);

    public const string HttpClientName = "gateway";
    public const string SyncPath = "api/edge/v1/sync";
    public const string CatalogPath = "api/edge/v1/catalog";
    public const string LeasePath = "fiscal/v1/number-ranges/lease";
    public const string ArchivePath = "fiscal/v1/documents";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.SyncIntervalSeconds), time);
        do
        {
            await RunOnceAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        await Guard(() => PushOnceAsync(cancellationToken), "push");
        BusinessMetrics.OutboxBacklog(await outbox.PendingCountAsync(cancellationToken));
        if (!await Guard(() => PullCatalogAsync(cancellationToken), "catalog")) _link.Failed("unreachable");
        await Guard(() => LeaseIfLowAsync(cancellationToken), "lease");
        await Guard(() => ArchiveOnceAsync(cancellationToken), "archive");
        if (operators is not null && time.GetUtcNow() >= _rosterDue) await Guard(() => PullOperatorsAsync(cancellationToken), "operators");
    }

    /// <summary>The roster, replaced whole. A failed pull keeps the last one: the store goes on checking PINs.</summary>
    public async Task<bool> PullOperatorsAsync(CancellationToken cancellationToken = default)
    {
        if (operators is null) return false;
        _rosterDue = time.GetUtcNow().AddMinutes(1); // a failed pull is retried in a minute, not every cycle
        using var response = await httpClients.CreateClient(HttpClientName).GetAsync(new Uri(OperatorsPath, UriKind.Relative), cancellationToken);
        if (!response.IsSuccessStatusCode) return false;

        var roster = await response.Content.ReadFromJsonAsync<List<RosterEntry>>(Storage.EdgeJson.Options, cancellationToken);
        if (roster is null) return false;
        await operators.ReplaceAsync(roster, cancellationToken);
        _rosterDue = time.GetUtcNow().Add(RosterEvery);
        return true;
    }

    /// <summary>One push. Returns how many messages got a verdict.</summary>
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

            var verdicts = (await response.Content.ReadFromJsonAsync<SyncResponse>(cancellationToken))?.Results ?? [];
            var accepted = verdicts.Where(v => v.Status is >= 200 and < 300 or 409).Select(v => v.Id).ToArray();
            await outbox.ConfirmAsync(accepted, time.GetUtcNow(), cancellationToken);

            foreach (var rejected in verdicts.Where(v => v.Status is >= 400 and < 500 and not 409))
            {
                await outbox.RejectAsync(rejected.Id, $"{rejected.Status}: {rejected.Detail}", time.GetUtcNow(), cancellationToken);
            }

            var answered = verdicts.Select(v => v.Id).ToHashSet();
            var unanswered = ids.Where(id => !answered.Contains(id)).ToArray();
            if (unanswered.Length > 0) await outbox.RecordFailureAsync(unanswered, "no verdict", cancellationToken);
            return answered.Count;
        }
        catch (Exception ex) when (LinkFailure.Is(ex))
        {
            // Offline is the normal case this component exists for, not an error.
            await outbox.RecordFailureAsync(ids, ex.Message, cancellationToken);
            LogOffline(logger, batch.Count);
            return 0;
        }
        catch (System.Text.Json.JsonException)
        {
            // A 200 whose body does not parse is not a confirmation of anything: the batch
            // stays pending, and the cloud's idempotency absorbs the resend (ADR-0030).
            await outbox.RecordFailureAsync(ids, "unreadable answer", cancellationToken);
            LogUnreadable(logger, batch.Count);
            return 0;
        }
    }

    /// <summary>
    /// Hands the authorised NFC-e to the cloud archive, oldest first. The return NF-e is
    /// built from that copy (ADR-0017), and the store may let a fiscal document go only
    /// once it is archived (ADR-0027). Returns how many the archive took this time.
    /// </summary>
    public async Task<int> ArchiveOnceAsync(CancellationToken cancellationToken = default)
    {
        var pending = await documents.UnarchivedAsync(options.Value.SyncBatchSize, cancellationToken);
        var archived = 0;
        foreach (var document in pending)
        {
            using var response = await httpClients.CreateClient(HttpClientName).PostAsJsonAsync(ArchivePath, new
            {
                storeId = options.Value.StoreId,
                accessKey = document.Key.Value,
                saleId = document.SaleId,
                issuedAt = document.IssuedAt,
                protocol = document.Protocol,
                xml = document.SignedXml,
            }, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                // Kept and retried: a refused fiscal document is a problem to look at, never one to drop.
                LogArchiveRefused(logger, document.Key.Value, (int)response.StatusCode);
                continue;
            }

            var answer = await response.Content.ReadFromJsonAsync<ArchivedAnswer>(cancellationToken);
            await documents.MarkArchivedAsync(document.Key, answer?.XmlUri ?? string.Empty, time.GetUtcNow(), cancellationToken);
            archived++;
        }

        return archived;
    }

    public async Task<bool> PullCatalogAsync(CancellationToken cancellationToken = default)
    {
        var since = await catalog.WatermarkAsync(cancellationToken);
        var path = since is null ? CatalogPath : $"{CatalogPath}?since={Uri.EscapeDataString(since)}";
        using var response = await httpClients.CreateClient(HttpClientName).GetAsync(new Uri(path, UriKind.Relative), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            _link.Failed($"http_{(int)response.StatusCode}"); // the gateway answered, the cloud behind it did not
            return false;
        }

        _link.Answered(response.Headers.Date);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotModified)
        {
            BusinessMetrics.CatalogApplied(time.GetUtcNow()); // nothing new: the replica is current as of now
            return false;
        }

        var delta = await response.Content.ReadFromJsonAsync<CatalogDelta>(Storage.EdgeJson.Options, cancellationToken);
        if (delta is null) return false;
        await catalog.ApplyAsync(delta, cancellationToken);
        BusinessMetrics.CatalogApplied(time.GetUtcNow());
        return true;
    }

    public async Task<bool> LeaseIfLowAsync(CancellationToken cancellationToken = default)
    {
        var edge = options.Value;
        if (await numbers.RemainingAsync(NfceDocument.Model, fiscal.Series, cancellationToken) >= edge.NumberRangeLowWater) return false;

        using var response = await httpClients.CreateClient(HttpClientName).PostAsJsonAsync(LeasePath, new
        {
            deviceId = edge.DeviceId,
            cnpj = fiscal.Cnpj,
            model = NfceDocument.Model,
            series = fiscal.Series,
            size = edge.NumberRangeBlock,
        }, cancellationToken);
        if (!response.IsSuccessStatusCode) return false;

        var lease = await response.Content.ReadFromJsonAsync<LeasedRange>(cancellationToken);
        if (lease is null) return false;
        await numbers.SaveLeaseAsync(NumberRange.Lease(edge.Device, lease.Model, lease.Series, lease.Start, lease.End), cancellationToken);
        return true;
    }

    /// <summary>Runs one step; false when the cloud could not be reached at all.</summary>
    private async Task<bool> Guard(Func<Task> step, string name)
    {
        try
        {
            await step();
        }
        catch (Exception ex) when (LinkFailure.Is(ex) || ex is TaskCanceledException)
        {
            LogStepOffline(logger, name);
            return false;
        }
        catch (System.Text.Json.JsonException)
        {
            LogStepOffline(logger, name); // it answered, with something unreadable
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Anything else the cloud sent that this build cannot apply (an unknown price rule
            // kind, say) fails this step only. Letting it escape would stop the host - and the
            // tills with it - over data the store can keep selling without; the step is
            // retried every cycle and the error stays visible in the logs until it is fixed.
            LogStepFailed(logger, ex, name);
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Sync step {Step} failed; the store keeps selling and the step is retried next cycle")]
    private static partial void LogStepFailed(ILogger logger, Exception exception, string step);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloud answered a batch of {Count} with an unreadable body; they stay pending")]
    private static partial void LogUnreadable(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Information, Message = "Cloud unreachable; {Count} messages stay in the local outbox")]
    private static partial void LogOffline(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloud rejected a batch of {Count} with HTTP {Status}; they stay pending")]
    private static partial void LogRejected(ILogger logger, int count, int status);

    [LoggerMessage(Level = LogLevel.Error, Message = "The cloud archive refused NFC-e {AccessKey} with HTTP {Status}; it stays on the store and is retried")]
    private static partial void LogArchiveRefused(ILogger logger, string accessKey, int status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sync step {Step} skipped: cloud unreachable")]
    private static partial void LogStepOffline(ILogger logger, string step);
}
