using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Returns;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Tef;
using RetailFlow.Telemetry;

namespace RetailFlow.StoreEdge.LocalApi;

/// <summary>The exchange as the till sends it - the same shape the cloud's POST /exchanges takes.</summary>
internal sealed record ExchangeRequest(Guid ExchangeId, ReturnRequest Return, CheckoutRequest Sale);

internal sealed record ExchangeResponse(Guid ExchangeId, ReturnResponse Return, CheckoutResponse Sale);

/// <summary>
/// An exchange at the counter, with or without the cloud (ADR-0017): a return that becomes
/// store credit and a new sale that spends all of it, sharing one exchange id. Both or
/// neither: the return is checked first, the new sale is priced and its NFC-e issued, and
/// only then are both written - session, sale, return and one message to the cloud - in a
/// single SQLite transaction. A new sale that is refused (no price, short payment, SEFAZ
/// rejection) leaves no return behind, so the item can still come back.
///
/// The NFC-e cannot be issued inside the write transaction (other tills wait on it), so the
/// sale's <see cref="ReturnLocks"/> is held from the history read to the commit: no other
/// return of the same sale can slip in between and make the issued document's credit wrong.
/// </summary>
internal sealed class ExchangeDesk(
    ReturnDesk returnDesk,
    Checkout checkout,
    EdgeSales sales,
    EdgeCashSessions sessions,
    EdgeReturns returns,
    ReturnLocks locks,
    LocalOutbox outbox,
    LocalDatabase db,
    IOptions<EdgeOptions> options,
    TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<LocalOutcome> RunAsync(ExchangeRequest body, CancellationToken ct = default)
    {
        if (body is null || body.ExchangeId == Guid.Empty || body.Sale is not { Lines: not null, Payments: not null } || body.Sale.SaleId == Guid.Empty)
        {
            return LocalOutcome.Fail(StatusCodes.Status400BadRequest, "exchanges.malformed");
        }

        if (ReturnDesk.Problems(body.Return) is { } returnProblem) return returnProblem;
        if (body.Return.SaleId == body.Sale.SaleId || body.Return.RegisterId != body.Sale.RegisterId)
        {
            return LocalOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "exchanges.not_one_counter",
                "The return and the new sale are two sales, made at the same register.");
        }

        var credits = body.Sale.Payments.Where(p => TenderCodes.TryParse(p.Method, out var m) && m == PaymentMethod.StoreCredit).ToList();
        if (credits.Count != 1)
        {
            return LocalOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "exchanges.credit_mismatch",
                "The new sale spends the return's credit in exactly one store_credit tender.");
        }

        var started = time.GetTimestamp();
        await using var held = await locks.AcquireAsync(body.Return.SaleId, ct);
        if (await returns.ExchangeResponseOfAsync(body.ExchangeId, ct) is { } recorded) return LocalOutcome.Ok(recorded, StatusCodes.Status200OK);
        if (await returns.ResponseOfAsync(body.Return.ReturnId, ct) is not null)
        {
            return LocalOutcome.Fail(StatusCodes.Status409Conflict, "returns.duplicate", $"Return {body.Return.ReturnId} was already recorded on its own.");
        }

        if (await sales.ResponseOfAsync(body.Sale.SaleId, ct) is not null)
        {
            return LocalOutcome.Fail(StatusCodes.Status409Conflict, "sales.duplicate_transaction", $"Sale {body.Sale.SaleId} was already recorded on its own.");
        }

        var now = time.GetUtcNow();
        var (counted, returnFailure) = await returnDesk.CountAsync(body.Return, body.ExchangeId, now, ct);
        if (counted is null) return returnFailure!;
        var (completed, loaded) = counted;

        if (credits[0].Amount != completed.Total.Amount)
        {
            return LocalOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "exchanges.credit_mismatch",
                $"The return is worth {completed.Total.Amount:F2} in store credit; the new sale spends {credits[0].Amount:F2}.");
        }

        // The credit goes out and comes back in on the same session: nothing leaves the drawer.
        var credited = loaded.Session.RecordRefund(PaymentMethod.StoreCredit, completed.Total);
        if (credited.IsFailure) return ReturnDesk.Fail(credited.Error);

        var (sold, saleFailure) = await checkout.PrepareAsync(body.Sale, loaded.Session, body.ExchangeId, ct);
        if (sold is null) return saleFailure!;

        var returnResponse = new ReturnResponse(completed.Id.Value, completed.SaleId, completed.Total.Amount,
            [new ReturnRefundResponse(TenderCodes.Of(PaymentMethod.StoreCredit), completed.Total.Amount, "refunded")]);
        var response = JsonSerializer.Serialize(new ExchangeResponse(body.ExchangeId, returnResponse, sold.Receipt), Json);

        // One message: the cloud records the exchange whole, through its own POST /exchanges.
        var payload = new JsonObject
        {
            ["exchangeId"] = body.ExchangeId,
            ["return"] = JsonSerializer.SerializeToNode(ReturnDesk.CloudPayload(body.Return, now), Json),
            ["sale"] = JsonNode.Parse(sold.CloudPayload),
        };

        try
        {
            await using var connection = await db.OpenAsync(ct);
            await using var tx = connection.BeginTransaction();
            await checkout.SettleTefAsync(sold, tx, ct);
            await sessions.SaveAsync(loaded.Session, loaded.Version, tx, ct);
            await sales.AddAsync(sold.Sale, sold.Response, tx, ct);
            await returns.AddAsync(completed, JsonSerializer.Serialize(returnResponse, Json), tx, ct);
            await returns.AddExchangeAsync(body.ExchangeId, response, tx, ct);
            await outbox.EnqueueAsync(Checkout.Message(options.Value, body.ExchangeId, LocalApiEndpoints.ExchangeCompletedType, payload.ToJsonString(Json), time), tx, ct);
            await tx.CommitAsync(ct);
        }
        catch (EdgeConcurrencyException)
        {
            return LocalOutcome.Fail(StatusCodes.Status409Conflict, "cashier.concurrent_update", "The cash session changed meanwhile; retry the same exchange.");
        }
        catch (TefCaptureUnavailableException ex)
        {
            return LocalOutcome.Fail(StatusCodes.Status409Conflict, ex.Code, ex.Message);
        }

        BusinessMetrics.SaleClosed(time.GetElapsedTime(started), sold.Receipt.Emission);
        return LocalOutcome.Ok(response, StatusCodes.Status201Created);
    }
}
