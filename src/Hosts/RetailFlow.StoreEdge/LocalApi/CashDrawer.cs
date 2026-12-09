using System.Text.Json;
using Microsoft.Extensions.Options;
using RetailFlow.Cashier;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.Results;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.LocalApi;

/// <summary>Sangria (<c>withdrawal</c>) or suprimento (<c>supply</c>), authorised by someone other than the drawer.</summary>
internal sealed record CashMovementRequest(string Kind, decimal Amount, string Reason, Guid AuthorizedBy);

/// <summary>What the operator counted, per payment method code - before seeing what was expected.</summary>
internal sealed record CashCountRequest(IReadOnlyDictionary<string, decimal> Declared);

internal sealed record CashCloseRequest(string? Justification = null);

internal sealed record CashCountLine(string Method, decimal Declared, decimal Expected, decimal Difference);

internal sealed record CashSessionStateResponse(Guid SessionId, string RegisterId, DateOnly BusinessDate, string Status);

internal sealed record CashCountResponse(Guid SessionId, IReadOnlyList<CashCountLine> Counts);

internal sealed record CashClosedResponse(Guid SessionId, string RegisterId, DateOnly BusinessDate, DateTimeOffset ClosedAt, string? Justification, IReadOnlyList<CashCountLine> Counts);

/// <summary>
/// The drawer through the day and at its end (ADR-0018), at the store and without the
/// cloud: sangria and suprimento, then the blind count - the operator declares per
/// method, and only the answer to that declaration shows what was expected - then the
/// close, which needs a justification when a difference is above the tolerance.
///
/// Each step is saved at once, so a restart in the middle of a count does not reset it.
/// The close is the one step the cloud hears about: one message with the movements, the
/// declaration and the close, which the cloud replays on its own copy of the session.
/// </summary>
internal sealed class CashDrawer(EdgeCashSessions sessions, LocalOutbox outbox, LocalDatabase db, IOptions<EdgeOptions> options, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<LocalOutcome> MoveAsync(Guid sessionId, CashMovementRequest body, CancellationToken ct = default) =>
        ChangeAsync(sessionId, session =>
        {
            ArgumentNullException.ThrowIfNull(body);
            var amount = new Money(body.Amount, Currency.BRL);
            var moved = body.Kind?.ToLowerInvariant() switch
            {
                "withdrawal" => session.Withdraw(amount, body.Reason, body.AuthorizedBy, time.GetUtcNow()),
                "supply" => session.Supply(amount, body.Reason, body.AuthorizedBy, time.GetUtcNow()),
                _ => Result.Failure(Error.Validation("cashier.unknown_movement", $"Unknown movement '{body.Kind}': withdrawal or supply.")),
            };
            return (moved, State(session));
        }, ct);

    public Task<LocalOutcome> BeginClosingAsync(Guid sessionId, CancellationToken ct = default) =>
        ChangeAsync(sessionId, session => (session.BeginClosing(), State(session)), ct);

    public Task<LocalOutcome> CountAsync(Guid sessionId, CashCountRequest body, CancellationToken ct = default) =>
        ChangeAsync(sessionId, session =>
        {
            ArgumentNullException.ThrowIfNull(body);
            var declared = new Dictionary<PaymentMethod, decimal>();
            foreach (var (code, amount) in body.Declared ?? new Dictionary<string, decimal>())
            {
                if (!TenderCodes.TryParse(code, out var method))
                {
                    return (Result.Failure(Error.Validation("cashier.unknown_method", $"Unknown payment method '{code}'.")), null!);
                }

                declared[method] = amount;
            }

            var counted = session.Declare(declared, time.GetUtcNow());
            return counted.IsFailure
                ? (Result.Failure(counted.Error), null!)
                : (Result.Success(), new CashCountResponse(session.Id.Value, Lines(counted.Value)));
        }, ct);

    /// <summary>
    /// Closes the counted session and tells the cloud, in one SQLite transaction. A till
    /// retrying a close that went through gets the same answer, not an error.
    /// </summary>
    public async Task<LocalOutcome> CloseAsync(Guid sessionId, CashCloseRequest body, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (await sessions.GetAsync(CashSessionId.From(sessionId), ct) is not { } loaded)
        {
            return LocalOutcome.Fail(StatusCodes.Status404NotFound, "cashier.session_not_found");
        }

        var session = loaded.Session;
        if (session.Status == CashSessionStatus.Closed && !session.AutoClosed)
        {
            return LocalOutcome.Ok(JsonSerializer.Serialize(Closed(session), Json), StatusCodes.Status200OK);
        }

        var closed = session.Close(options.Value.CashTolerance, body.Justification, time.GetUtcNow());
        if (closed.IsFailure) return LocalOutcome.From(closed.Error);

        await using var connection = await db.OpenAsync(ct);
        await using var tx = connection.BeginTransaction();
        try
        {
            await sessions.SaveAsync(session, loaded.Version, tx, ct);
        }
        catch (EdgeConcurrencyException)
        {
            return LocalOutcome.Fail(StatusCodes.Status409Conflict, "cashier.concurrent_update", "The session changed meanwhile; retry the close.");
        }

        // A message id of its own: the session's id already keyed its opening in the cloud.
        await outbox.EnqueueAsync(Checkout.Message(options.Value, Guid.CreateVersion7(), LocalApiEndpoints.SessionClosedType, CloudPayload(session), time), tx, ct);
        await tx.CommitAsync(ct);
        return LocalOutcome.Ok(JsonSerializer.Serialize(Closed(session), Json), StatusCodes.Status201Created);
    }

    private async Task<LocalOutcome> ChangeAsync(Guid sessionId, Func<CashSession, (Result Result, object Response)> change, CancellationToken ct)
    {
        if (await sessions.GetAsync(CashSessionId.From(sessionId), ct) is not { } loaded)
        {
            return LocalOutcome.Fail(StatusCodes.Status404NotFound, "cashier.session_not_found");
        }

        var (result, response) = change(loaded.Session);
        if (result.IsFailure) return LocalOutcome.From(result.Error);

        try
        {
            await sessions.SaveAsync(loaded.Session, loaded.Version, null, ct);
        }
        catch (EdgeConcurrencyException)
        {
            return LocalOutcome.Fail(StatusCodes.Status409Conflict, "cashier.concurrent_update", "The session changed meanwhile; retry.");
        }

        return LocalOutcome.Ok(JsonSerializer.Serialize(response, response.GetType(), Json), StatusCodes.Status200OK);
    }

    private static CashSessionStateResponse State(CashSession session) =>
        new(session.Id.Value, session.Register.Value, session.BusinessDate.Value, session.Status.ToString().ToLowerInvariant());

    private static List<CashCountLine> Lines(IEnumerable<ClosingCount> counts) =>
        [.. counts.Select(c => new CashCountLine(TenderCodes.Of(c.Method), c.Declared, c.Expected, c.Difference))];

    private static CashClosedResponse Closed(CashSession session) => new(
        session.Id.Value, session.Register.Value, session.BusinessDate.Value, session.ClosedAt!.Value, session.Justification, Lines(session.Counts));

    /// <summary>
    /// What the cloud replays on its copy of the session: the movements, the declaration
    /// and the close. Not the expected figures - the cloud has its own, from the sales and
    /// returns it received, and a difference between the two is what the day's audit is for.
    /// </summary>
    private static string CloudPayload(CashSession session) => JsonSerializer.Serialize(new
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
    }, Json);
}
