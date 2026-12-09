using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Api.ErrorHandling;
using RetailFlow.Api.Idempotency;
using RetailFlow.Api.Sales;
using RetailFlow.Api.Tenancy;
using RetailFlow.Cashier.Persistence;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Payments.Persistence;
using RetailFlow.Platform.Persistence;
using RetailFlow.Returns.Persistence;
using RetailFlow.Sales.Persistence;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.StockLedger.Persistence;
using Wolverine.EntityFrameworkCore;

namespace RetailFlow.Api.Returns;

/// <summary>
/// An exchange as the till sends it (ADR-0017): not a type of its own, but a return and a
/// new sale sharing <see cref="ExchangeId"/>. The return becomes store credit, and the new
/// sale spends all of it in one <c>store_credit</c> tender; the customer pays any
/// difference with the other tenders.
/// </summary>
internal sealed record RecordExchangeRequest(Guid ExchangeId, RecordReturnRequest Return, RecordSaleRequest Sale);

internal sealed record ExchangeRecordedResponse(Guid ExchangeId, ReturnRecordedResponse Return, SaleRecordedResponse Sale);

internal static class ExchangeEndpoints
{
    public const string Endpoint = "POST /exchanges";

    public static IEndpointRouteBuilder MapExchangeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/exchanges", async (HttpContext http, ExchangeRecorder recorder, CancellationToken ct) =>
        {
            if (RequestContext.StoreOf(http.User) is not { } store)
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "The token carries no store");
            }

            var (request, rejection) = await IdempotentRequest.ReadAsync(http, Endpoint);
            return request is null ? rejection! : (await recorder.RecordAsync(store, request, ct)).ToHttp(http);
        }).RequireAuthorization().WithName("RecordExchange");
        return app;
    }
}

/// <summary>
/// Records both halves of an exchange in ONE transaction. ADR-0016/0017 ask for the return
/// to be compensated if the new sale fails; in the cloud both are local writes of the same
/// modular monolith, so the compensation is the rollback: a sale that is refused (no open
/// session, short payment, duplicate key...) leaves no return, no stock movement, no credit
/// and no event behind. Compensation proper - undoing effects outside this transaction -
/// only exists at the till, where the new sale's card payment is an external effect.
/// </summary>
internal sealed class ExchangeRecorder(
    RequestContext context,
    ReturnRecorder returnRecorder,
    SaleRecorder saleRecorder,
    ReturnsDbContext returns,
    SalesDbContext sales,
    SharedDbContext shared,
    CashierDbContext cashier,
    PaymentsDbContext payments,
    StockLedgerDbContext stock,
    IIdempotencyStore idempotency,
    IDbContextOutbox outbox,
    TimeProvider time)
{
    private const string StoreCredit = "store_credit";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public Task<ApiOutcome> RecordAsync(StoreId store, IdempotentRequest request, CancellationToken cancellationToken) =>
        RecordAsync(store, request, fromStoreEdge: false, cancellationToken);

    /// <param name="fromStoreEdge">Replayed from a Store Edge outbox: the counter's time is honoured (see <see cref="ReturnRecorder.WhenOf"/>).</param>
    public async Task<ApiOutcome> RecordAsync(StoreId store, IdempotentRequest request, bool fromStoreEdge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        RecordExchangeRequest? body;
        try
        {
            body = JsonSerializer.Deserialize<RecordExchangeRequest>(request.Body, Json);
        }
        catch (JsonException ex)
        {
            return ApiOutcome.Fail(StatusCodes.Status400BadRequest, "exchanges.malformed", ex.Message);
        }

        if (body is null || body.ExchangeId == Guid.Empty || body.Sale is not { SaleId: var newSale, Lines: not null, Payments: not null } || newSale == Guid.Empty)
        {
            return ApiOutcome.Fail(StatusCodes.Status400BadRequest, "exchanges.malformed");
        }

        if (ReturnRecorder.Problems(body.Return) is { } returnProblem) return returnProblem;
        if (body.Return.SaleId == body.Sale.SaleId || body.Return.RegisterId != body.Sale.RegisterId)
        {
            return ApiOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "exchanges.not_one_counter",
                "The return and the new sale are two sales, made at the same register.");
        }

        var credits = body.Sale.Payments.Where(p => p.Method == StoreCredit).ToList();
        if (credits.Count != 1)
        {
            return ApiOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "exchanges.credit_mismatch",
                "The new sale spends the return's credit in exactly one store_credit tender.");
        }

        await using var unit = await SharedTransaction.BeginAsync(returns, cancellationToken);
        unit.Join(sales);
        unit.Join(shared);
        unit.Join(cashier);
        unit.Join(payments);
        unit.Join(stock);

        if (await request.BeginAsync(idempotency, context.Tenant, cancellationToken) is { } shortCircuit)
        {
            return shortCircuit;
        }

        var now = ReturnRecorder.WhenOf(body.Return, fromStoreEdge, time.GetUtcNow());
        var (returned, returnFailure) = await returnRecorder.StageAsync(
            store, body.Return with { ExchangeId = body.ExchangeId }, asStoreCredit: true, now, cancellationToken);
        if (returnFailure is not null) return returnFailure;

        var credit = returned!.Return.Total.Amount;
        if (credits[0].Amount != credit)
        {
            return ApiOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "exchanges.credit_mismatch",
                $"The return is worth {credit:F2} in store credit; the new sale spends {credits[0].Amount:F2}.");
        }

        // Refused here means refused as a whole: returning before the commit rolls the return back too.
        var (sold, saleFailure) = await saleRecorder.StageAsync(store, body.Sale, body.ExchangeId, now, cancellationToken);
        if (saleFailure is not null) return saleFailure;

        var response = new ExchangeRecordedResponse(body.ExchangeId, returned.Response, sold!.Response);
        var responseJson = JsonSerializer.Serialize(response, Json);

        try
        {
            await sales.SaveChangesAsync(cancellationToken);
            await cashier.SaveChangesAsync(cancellationToken);
            await payments.SaveChangesAsync(cancellationToken);
            await stock.SaveChangesAsync(cancellationToken);
            await request.CompleteAsync(idempotency, context.Tenant, StatusCodes.Status201Created, responseJson, cancellationToken);

            // Both events in the same envelope transaction: consumers see the exchange whole or not at all.
            outbox.Enroll(returns);
            await outbox.PublishAsync(returned.Event);
            await outbox.PublishAsync(sold.Event);
            await outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return ApiOutcome.Conflict("exchanges.duplicate", $"Exchange {body.ExchangeId} was recorded concurrently.");
        }
        catch (DbUpdateConcurrencyException)
        {
            return ApiOutcome.Conflict("cashier.concurrent_update", "The cash session changed meanwhile; retry with the same Idempotency-Key.", retryAfter: true);
        }

        return ApiOutcome.Ok(StatusCodes.Status201Created, responseJson);
    }
}
