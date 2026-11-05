using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Api.ErrorHandling;
using RetailFlow.Api.Idempotency;
using RetailFlow.Api.Tenancy;
using RetailFlow.Cashier;
using RetailFlow.Cashier.Persistence;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Platform.Persistence;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Api.Cashier;

/// <summary>
/// The business date comes from the till, which knows the store's clock and the hour its
/// day starts (BusinessDate.Resolve). The cloud does not recompute it: a sale at 01:30
/// after a late close belongs to the previous day, and only the store can say so.
/// </summary>
internal sealed record OpenCashSessionRequest(Guid SessionId, string RegisterId, Guid OperatorId, DateOnly BusinessDate, decimal OpeningFloat);

internal sealed record CashSessionOpenedResponse(Guid SessionId, string RegisterId, DateOnly BusinessDate);

internal static class CashSessionEndpoints
{
    public const string OpenEndpoint = "POST /cash-sessions";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapCashSessionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/cash-sessions", OpenAsync).RequireAuthorization().WithName("OpenCashSession");
        return app;
    }

    private static async Task<IResult> OpenAsync(
        HttpContext http,
        RequestContext context,
        CashierDbContext cashier,
        SharedDbContext shared,
        ICashSessionRepository sessions,
        IIdempotencyStore idempotency,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        if (RequestContext.StoreOf(http.User) is not { } store)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "The token carries no store");
        }

        var (request, rejection) = await IdempotentRequest.ReadAsync(http, OpenEndpoint);
        if (request is null) return rejection!;

        var body = JsonSerializer.Deserialize<OpenCashSessionRequest>(request.Body, Json);
        if (body is null || body.SessionId == Guid.Empty || string.IsNullOrWhiteSpace(body.RegisterId) || body.OpeningFloat < 0m)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Malformed cash session");
        }

        await using var unit = await SharedTransaction.BeginAsync(cashier, cancellationToken);
        unit.Join(shared);

        if (await request.BeginAsync(idempotency, context.Tenant, http, cancellationToken) is { } shortCircuit)
        {
            return shortCircuit;
        }

        var session = CashSession.Open(
            CashSessionId.From(body.SessionId), context.Tenant, store, RegisterId.From(body.RegisterId), body.OperatorId,
            BusinessDate.From(body.BusinessDate), new Money(body.OpeningFloat, Currency.BRL), time.GetUtcNow());
        await sessions.AddAsync(session, cancellationToken);

        var responseJson = JsonSerializer.Serialize(new CashSessionOpenedResponse(body.SessionId, body.RegisterId, body.BusinessDate), Json);
        try
        {
            await cashier.SaveChangesAsync(cancellationToken);
            await request.CompleteAsync(idempotency, context.Tenant, StatusCodes.Status201Created, responseJson, cancellationToken);
            await unit.CommitAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problems.Conflict("cashier.register_busy", $"Register {body.RegisterId} already has an active session.");
        }

        return Results.Content(responseJson, "application/json", statusCode: StatusCodes.Status201Created);
    }
}
