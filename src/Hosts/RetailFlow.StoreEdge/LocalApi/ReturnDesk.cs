using System.Text.Json;
using Microsoft.Extensions.Options;
using RetailFlow.Returns;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.Results;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Returns;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.LocalApi;

internal sealed record ReturnItemRequest(int SaleLine, decimal Quantity, string Reason);

/// <summary>
/// What happened to one share of the refund plan at the counter. A card or Pix refund
/// needs the acquirer: confirmed, it carries the refund's TEF reference; with the link
/// down it is not confirmed, and the cloud keeps it as owed until it is done.
/// </summary>
internal sealed record RefundResultRequest(
    int PaymentIndex, bool Confirmed, string? AcquirerNsu = null, string? TefTransactionId = null, string? AuthorizationCode = null);

/// <summary>The return as the till sends it - the same shape the cloud's POST /returns takes.</summary>
internal sealed record ReturnRequest(
    Guid ReturnId,
    Guid SaleId,
    string RegisterId,
    IReadOnlyList<ReturnItemRequest> Items,
    IReadOnlyList<RefundResultRequest>? Refunds = null,
    Guid? ApprovedBy = null,
    Counterparty? Consumer = null,
    string? ApproverPin = null);

internal sealed record ReturnRefundResponse(string Method, decimal Amount, string Status);

internal sealed record ReturnResponse(Guid ReturnId, Guid SaleId, decimal Total, IReadOnlyList<ReturnRefundResponse> Refunds);

/// <summary>A return checked and completed at the counter, with the register's session it will be saved with.</summary>
internal sealed record CountedReturn(Return Return, EdgeCashSessions.Loaded Session);

/// <summary>
/// A return at the counter, with or without the cloud (ADR-0005, ADR-0017). The rules run
/// here against the sale and the earlier returns this store recorded, so the customer
/// leaves with an answer; then the return goes to the cloud through the outbox, where the
/// same rules run again on the cloud's copy, the stock comes back and the return NF-e is
/// issued - in the cloud, where the A1 for model 55 is (ADR-0006).
///
/// What the counter cannot finish offline it does not pretend to: cash leaves the drawer at
/// once; a card refund without the acquirer is recorded as not confirmed and stays owed.
/// </summary>
internal sealed class ReturnDesk(
    EdgeSales sales,
    EdgeCashSessions sessions,
    EdgeReturns returns,
    ReturnLocks locks,
    LocalOutbox outbox,
    LocalDatabase db,
    ReturnSettings settings,
    IOptions<EdgeOptions> options,
    TimeProvider time,
    OperatorRoster? operators = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The return, the drawer's figures and the message to the cloud in one SQLite
    /// transaction. The same return id twice returns the first answer - the till retries.
    /// </summary>
    public async Task<LocalOutcome> RunAsync(ReturnRequest body, CancellationToken ct = default)
    {
        if (Problems(body) is { } problem) return problem;

        await using var held = await locks.AcquireAsync(body.SaleId, ct);
        if (await returns.ResponseOfAsync(body.ReturnId, ct) is { } recorded) return LocalOutcome.Ok(recorded, StatusCodes.Status200OK);

        var now = time.GetUtcNow();
        var (counted, failure) = await CountAsync(body, exchangeId: null, now, ct);
        if (counted is null) return failure!;
        var (completed, loaded) = counted;

        var refunds = new List<ReturnRefundResponse>();
        foreach (var share in completed.RefundPlan())
        {
            var confirmed = share.Method == PaymentMethod.Cash || body.Refunds?.FirstOrDefault(r => r.PaymentIndex == share.PaymentIndex)?.Confirmed == true;
            if (confirmed)
            {
                var drawer = loaded.Session.RecordRefund(share.Method, share.Amount);
                if (drawer.IsFailure) return Fail(drawer.Error);
            }

            refunds.Add(new ReturnRefundResponse(TenderCodes.Of(share.Method), share.Amount.Amount, confirmed ? "refunded" : "refund_failed"));
        }

        var response = JsonSerializer.Serialize(new ReturnResponse(completed.Id.Value, completed.SaleId, completed.Total.Amount, refunds), Json);
        try
        {
            await using var connection = await db.OpenAsync(ct);
            await using var tx = connection.BeginTransaction();
            await sessions.SaveAsync(loaded.Session, loaded.Version, tx, ct);
            await returns.AddAsync(completed, response, tx, ct);
            await outbox.EnqueueAsync(Checkout.Message(options.Value, completed.Id.Value, LocalApiEndpoints.ReturnCompletedType,
                JsonSerializer.Serialize(CloudPayload(body, now), Json), time), tx, ct);
            await tx.CommitAsync(ct);
        }
        catch (EdgeConcurrencyException)
        {
            return LocalOutcome.Fail(StatusCodes.Status409Conflict, "cashier.concurrent_update", "The cash session changed meanwhile; retry the same return.");
        }

        return LocalOutcome.Ok(response, StatusCodes.Status201Created);
    }

    /// <summary>What makes a return unusable before anything is read: its shape, and the consumer the NF-e must name.</summary>
    public static LocalOutcome? Problems(ReturnRequest? body)
    {
        if (body is null || body.ReturnId == Guid.Empty || body.SaleId == Guid.Empty || body.Items is not { Count: > 0 })
        {
            return LocalOutcome.Fail(StatusCodes.Status400BadRequest, "returns.malformed");
        }

        return Counterparty.ProblemOf(body.Consumer) is { } consumer ? Fail(consumer) : null;
    }

    /// <summary>
    /// The return checked and completed against this store's sale and the returns already
    /// taken from it. The caller holds the sale's <see cref="ReturnLocks"/> until it has
    /// written the result, and saves the session it gets back.
    /// </summary>
    public async Task<(CountedReturn? Counted, LocalOutcome? Failure)> CountAsync(
        ReturnRequest body, Guid? exchangeId, DateTimeOffset now, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);

        // Above the limit a manager authorizes, with their own PIN, checked here and not at the till (ADR-0038).
        if (operators is not null && body.ApprovedBy is { } approver
            && OperatorRefusal.Of(await operators.VerifyAsync(approver, body.ApproverPin, "manager", ct)) is { } refused)
        {
            return (null, refused);
        }

        // Only sales made at this Edge are here. One older than the store's database, or
        // made at another store, is returned through the cloud.
        if (await sales.GetAsync(body.SaleId, ct) is not { } sale)
        {
            return (null, LocalOutcome.Fail(StatusCodes.Status404NotFound, "returns.sale_not_found", "Not a sale of this store's Edge."));
        }

        if (await sessions.GetActiveAsync(RegisterId.From(body.RegisterId), null, ct) is not { } loaded)
        {
            return (null, LocalOutcome.Fail(StatusCodes.Status409Conflict, "returns.no_open_session"));
        }

        var counted = ReturnAtCounter.Record(
            ReturnId.From(body.ReturnId), sale, await returns.HistoryAsync(sale.Id.Value, ct), loaded.Session.OperatorId,
            body.Items.Select(i => new CountedItem(i.SaleLine, i.Quantity, i.Reason)),
            body.ApprovedBy, exchangeId, settings, now);
        return counted.IsFailure ? (null, Fail(counted.Error)) : (new CountedReturn(counted.Value, loaded), null);
    }

    /// <summary>
    /// What the cloud's POST /returns expects - the till's request as it was, plus the
    /// counter's time: the cloud measures the regret window against it, not against the
    /// moment the link came back.
    /// </summary>
    internal static object CloudPayload(ReturnRequest body, DateTimeOffset at) => new
    {
        returnId = body.ReturnId,
        saleId = body.SaleId,
        registerId = body.RegisterId,
        items = body.Items,
        refunds = body.Refunds,
        approvedBy = body.ApprovedBy,
        consumer = body.Consumer,
        returnedAt = at,
    };

    internal static LocalOutcome Fail(Error error) => LocalOutcome.From(error);
}
