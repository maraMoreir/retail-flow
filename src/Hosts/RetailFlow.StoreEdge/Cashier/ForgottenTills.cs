using System.Text.Json;
using Microsoft.Extensions.Options;
using RetailFlow.Cashier;
using RetailFlow.Coordination.EventualConsistency;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Cashier;

/// <summary>
/// The till left open from a past day (ADR-0018: "caixa esquecido aberto da véspera"). It
/// keeps its business day open, so the day's manifest never leaves (ADR-0033), and it
/// blocks the next shift on that register. Past the limit it is closed without a count and
/// flagged as automatic - it never passes for a counted close - and the cloud is told,
/// through the outbox, in the same transaction.
/// </summary>
internal sealed partial class ForgottenTills(
    EdgeCashSessions sessions,
    LocalOutbox outbox,
    LocalDatabase db,
    IOptions<EdgeOptions> options,
    TimeProvider time,
    ILogger<ForgottenTills> logger)
{
    public const string ClosedType = "cash_session.closed.v1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Closes every session of a day before <paramref name="today"/> open longer than the limit; returns how many.</summary>
    public async Task<int> CloseAsync(DateOnly today, CancellationToken cancellationToken = default)
    {
        var limit = TimeSpan.FromHours(options.Value.AutoCloseAfterHours);
        var closed = 0;
        foreach (var loaded in await sessions.ActiveAsync(cancellationToken))
        {
            var session = loaded.Session;
            var now = time.GetUtcNow();
            if (session.BusinessDate.Value >= today || now - session.OpenedAt < limit) continue;
            if (session.AutoClose(now).IsFailure) continue;

            await using var connection = await db.OpenAsync(cancellationToken);
            await using var tx = connection.BeginTransaction();
            try
            {
                await sessions.SaveAsync(session, loaded.Version, tx, cancellationToken);
            }
            catch (EdgeConcurrencyException)
            {
                continue; // the operator got to it first: their close stands
            }

            await outbox.EnqueueAsync(new OutboxMessage
            {
                Tenant = options.Value.Tenant,
                OccurredAt = now,
                AggregateId = Guid.CreateVersion7(),
                Type = ClosedType,
                Payload = ClosedPayload(session),
            }, tx, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            LogAutoClosed(logger, session.Register.Value, session.BusinessDate.Value, session.OpenedAt);
            closed++;
        }

        return closed;
    }

    /// <summary>
    /// What the cloud replays on its copy of the session: the movements, the declaration
    /// and the close. Not the expected figures - the cloud has its own, from the sales and
    /// returns it received, and a difference between the two is what the day's audit is for.
    /// </summary>
    internal static string ClosedPayload(CashSession session) => JsonSerializer.Serialize(new
    {
        sessionId = session.Id.Value,
        registerId = session.Register.Value,
        businessDate = session.BusinessDate.Value,
        movements = session.Movements.Select(m => new
        {
            kind = m.Kind == CashMovementKind.Withdrawal ? "withdrawal" : "supply",
            amount = m.Amount.Amount,
            reason = m.Reason,
            authorizedBy = m.AuthorizedBy,
            occurredAt = m.OccurredAt,
        }),
        declared = session.Counts.ToDictionary(c => TenderCodes.Of(c.Method), c => c.Declared),
        countedAt = session.CountedAt,
        closedAt = session.ClosedAt,
        justification = session.Justification,
        autoClosed = session.AutoClosed,
    }, Json);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Register {Register} left open since {OpenedAt} (day {BusinessDate}): closed automatically, without a count")]
    private static partial void LogAutoClosed(ILogger logger, string register, DateOnly businessDate, DateTimeOffset openedAt);
}
