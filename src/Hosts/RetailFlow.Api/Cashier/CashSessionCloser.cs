using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Api.ErrorHandling;
using RetailFlow.Api.Idempotency;
using RetailFlow.Api.Tenancy;
using RetailFlow.Cashier;
using RetailFlow.Cashier.Persistence;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Platform.Persistence;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.Results;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Api.Cashier;

internal sealed record CashMovementReplay(string Kind, decimal Amount, string Reason, Guid AuthorizedBy, DateTimeOffset OccurredAt);

/// <summary>
/// A drawer closed at the store: its movements, the blind declaration and the close, as
/// they happened there. An automatic close (a till forgotten open, ADR-0018) has no
/// declaration and says so.
/// </summary>
internal sealed record CloseCashSessionRequest(
    Guid SessionId,
    IReadOnlyList<CashMovementReplay>? Movements,
    IReadOnlyDictionary<string, decimal>? Declared,
    DateTimeOffset? CountedAt,
    DateTimeOffset ClosedAt,
    string? Justification,
    bool AutoClosed = false);

internal sealed record CashCountLineResponse(string Method, decimal Declared, decimal Expected, decimal Difference);

internal sealed record CashSessionClosedResponse(Guid SessionId, IReadOnlyList<CashCountLineResponse> Counts);

/// <summary>
/// The close of a drawer, replayed from the Store Edge's outbox (ADR-0018: "fecha mesmo
/// offline"). The store already decided it - the operator counted, the tolerance was
/// applied, a justification was given where one was needed - so the cloud does not refuse
/// it again. What the cloud adds is its own expected figures, built from the sales and
/// returns it received: the counts it records are the store's declaration against the
/// cloud's expectation, and a difference the store did not see is a sale or a return that
/// never arrived - the day's audit picks it up.
/// </summary>
internal sealed class CashSessionCloser(
    RequestContext context,
    CashierDbContext cashier,
    SharedDbContext shared,
    ICashSessionRepository sessions,
    IIdempotencyStore idempotency)
{
    public const string Endpoint = "SYNC cash_session.closed.v1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ApiOutcome> CloseAsync(StoreId store, IdempotentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        CloseCashSessionRequest? body;
        try
        {
            body = JsonSerializer.Deserialize<CloseCashSessionRequest>(request.Body, Json);
        }
        catch (JsonException ex)
        {
            return ApiOutcome.Fail(StatusCodes.Status400BadRequest, "cashier.malformed", ex.Message);
        }

        if (body is null || body.SessionId == Guid.Empty || (!body.AutoClosed && (body.Declared is null || body.CountedAt is null)))
        {
            return ApiOutcome.Fail(StatusCodes.Status400BadRequest, "cashier.malformed");
        }

        var declared = new Dictionary<PaymentMethod, decimal>();
        foreach (var (code, amount) in body.Declared ?? new Dictionary<string, decimal>())
        {
            if (!StoredCodes.PaymentMethods.Any(kv => kv.Value == code))
            {
                return ApiOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "cashier.unknown_method", code);
            }

            declared[StoredCodes.Parse(StoredCodes.PaymentMethods, code)] = amount;
        }

        await using var unit = await SharedTransaction.BeginAsync(cashier, cancellationToken);
        unit.Join(shared);

        if (await request.BeginAsync(idempotency, context.Tenant, cancellationToken) is { } shortCircuit)
        {
            return shortCircuit;
        }

        var session = await sessions.GetByIdAsync(CashSessionId.From(body.SessionId), cancellationToken);
        if (session is null || session.Tenant != context.Tenant || session.Store != store)
        {
            return ApiOutcome.Fail(StatusCodes.Status404NotFound, "cashier.session_not_found");
        }

        foreach (var movement in body.Movements ?? [])
        {
            var amount = new Money(movement.Amount, Currency.BRL);
            var moved = movement.Kind switch
            {
                "withdrawal" => session.Withdraw(amount, movement.Reason, movement.AuthorizedBy, movement.OccurredAt),
                "supply" => session.Supply(amount, movement.Reason, movement.AuthorizedBy, movement.OccurredAt),
                _ => Result.Failure(Error.Validation("cashier.unknown_movement", movement.Kind)),
            };
            if (moved.IsFailure) return ApiOutcome.From(moved.Error);
        }

        IReadOnlyList<CashCountLineResponse> lines = [];
        if (body.AutoClosed)
        {
            var auto = session.AutoClose(body.ClosedAt);
            if (auto.IsFailure) return ApiOutcome.From(auto.Error);
        }
        else
        {
            var closing = session.BeginClosing();
            if (closing.IsFailure) return ApiOutcome.From(closing.Error);
            var counted = session.Declare(declared, body.CountedAt!.Value);
            if (counted.IsFailure) return ApiOutcome.From(counted.Error);

            // The tolerance was the store's to apply, and it did; here the close is a record.
            var closed = session.Close(decimal.MaxValue, body.Justification, body.ClosedAt);
            if (closed.IsFailure) return ApiOutcome.From(closed.Error);
            lines = [.. counted.Value.Select(c => new CashCountLineResponse(StoredCodes.PaymentMethods[c.Method], c.Declared, c.Expected, c.Difference))];
        }

        var responseJson = JsonSerializer.Serialize(new CashSessionClosedResponse(body.SessionId, lines), Json);
        try
        {
            await cashier.SaveChangesAsync(cancellationToken);
            await request.CompleteAsync(idempotency, context.Tenant, StatusCodes.Status201Created, responseJson, cancellationToken);
            await unit.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ApiOutcome.Conflict("cashier.concurrent_update", "The cash session changed meanwhile; retry.", retryAfter: true);
        }

        return ApiOutcome.Ok(StatusCodes.Status201Created, responseJson);
    }
}
