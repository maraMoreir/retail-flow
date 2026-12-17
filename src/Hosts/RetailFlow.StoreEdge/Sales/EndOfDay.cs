using System.Text.Json;
using Microsoft.Extensions.Options;
using RetailFlow.Coordination.EventualConsistency;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Sales;

/// <summary>
/// The end-of-day manifest, behind the trickle (Fase 7). Every sale already went to the
/// cloud on its own, as it happened; this sends, once per business day, the list of what
/// the store sold, so the cloud can check it recorded every one. It exists because the
/// trickle has a hole by design: a message the cloud refuses for a business reason is set
/// aside, so one bad sale does not hold the queue - and nothing else would notice.
///
/// A day is over when it is in the past and no register is still working on it (a till
/// open past midnight keeps yesterday open, until <see cref="ForgottenTills"/> closes it).
/// The manifest goes through the outbox, behind
/// every message of the day; it is enqueued in the same transaction that marks the day as
/// sent, so a crash sends it once or not yet, never twice and never not at all.
/// </summary>
internal sealed partial class EndOfDay(
    EdgeSales sales,
    EdgeCashSessions sessions,
    LocalOutbox outbox,
    LocalDatabase db,
    ForgottenTills forgotten,
    IOptions<EdgeOptions> options,
    TimeProvider time,
    ILogger<EndOfDay> logger) : BackgroundService
{
    public const string DayClosedType = "sales.day_closed.v1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), time);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogFailed(logger, ex);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Sends the manifest of every business day that is over and not sent yet; returns how many.</summary>
    public async Task<int> RunOnceAsync(CancellationToken cancellationToken = default)
    {
        var today = DateOnly.FromDateTime(time.GetLocalNow().DateTime);
        await forgotten.CloseAsync(today, cancellationToken); // a forgotten till must not hold its day open forever
        var working = await sessions.ActiveBusinessDatesAsync(cancellationToken);
        var sent = 0;
        foreach (var day in await sales.UnsentDaysAsync(today, cancellationToken))
        {
            if (working.Contains(day)) continue;

            var sold = await sales.OfDayAsync(day, cancellationToken);
            var payload = JsonSerializer.Serialize(new
            {
                businessDate = day,
                sales = sold.Select(s => new { saleId = s.Id.Value, total = s.Total.Amount }),
            }, Json);

            await using var connection = await db.OpenAsync(cancellationToken);
            await using var tx = connection.BeginTransaction();
            await sales.MarkDaySentAsync(day, time.GetUtcNow(), tx, cancellationToken);
            await outbox.EnqueueAsync(new OutboxMessage
            {
                Tenant = options.Value.Tenant,
                OccurredAt = time.GetUtcNow(),
                AggregateId = Guid.CreateVersion7(),
                Type = DayClosedType,
                Payload = payload,
            }, tx, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            LogSent(logger, day, sold.Count);
            sent++;
        }

        return sent;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Day {BusinessDate} closed: manifest of {Sales} sale(s) queued for the cloud")]
    private static partial void LogSent(ILogger logger, DateOnly businessDate, int sales);

    [LoggerMessage(Level = LogLevel.Warning, Message = "End-of-day manifest failed; retried on the next tick")]
    private static partial void LogFailed(ILogger logger, Exception exception);
}
