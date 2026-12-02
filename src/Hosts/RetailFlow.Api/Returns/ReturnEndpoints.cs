using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Api.ErrorHandling;
using RetailFlow.Api.Idempotency;
using RetailFlow.Api.Tenancy;
using RetailFlow.Cashier;
using RetailFlow.Cashier.Persistence;
using RetailFlow.Contracts.Returns;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Payments;
using RetailFlow.Payments.Persistence;
using RetailFlow.Platform.Persistence;
using RetailFlow.Returns;
using RetailFlow.Returns.Persistence;
using RetailFlow.Sales;
using RetailFlow.Sales.Persistence;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StockLedger;
using RetailFlow.StockLedger.Persistence;
using Wolverine.EntityFrameworkCore;

namespace RetailFlow.Api.Returns;

internal sealed record ReturnItemRequest(int SaleLine, decimal Quantity, string Reason);

/// <summary>
/// What happened to one share of the refund plan at the counter. A card or Pix refund
/// confirmed by the acquirer carries the refund's own TEF reference; one that was not
/// confirmed is recorded as awaiting refund. Cash is handed back from the drawer.
/// </summary>
internal sealed record RefundResultRequest(
    int PaymentIndex, bool Confirmed, string? AcquirerNsu = null, string? TefTransactionId = null, string? AuthorizationCode = null);

/// <summary>
/// A return as the till sends it, already done at the counter: the manager approved it
/// there when it was above the limit, the refunds were attempted there (the TEF
/// concentrator is in the store). The cloud re-checks every rule against the stored sale
/// and its earlier returns - the till is not trusted to have done it right.
/// </summary>
internal sealed record RecordReturnRequest(
    Guid ReturnId,
    Guid SaleId,
    string RegisterId,
    IReadOnlyList<ReturnItemRequest> Items,
    IReadOnlyList<RefundResultRequest>? Refunds = null,
    Guid? ApprovedBy = null,
    Guid? ExchangeId = null,
    ReturnConsumerRequest? Consumer = null,
    DateTimeOffset? ReturnedAt = null);

/// <summary>
/// The consumer, as the return NF-e names them (model 55 has a counterparty, address
/// included). Typed at the counter; passed on to the fiscal document and not kept in the
/// returns tables (ADR-0027).
/// </summary>
internal sealed record ReturnConsumerRequest(
    string Cpf, string Name, string Street, string Number, string District, int CityCode, string City, string State, string ZipCode);

internal sealed record ReturnRefundResponse(string Method, decimal Amount, string Status);

internal sealed record ReturnRecordedResponse(Guid ReturnId, Guid SaleId, decimal Total, IReadOnlyList<ReturnRefundResponse> Refunds);

/// <summary>A return staged on an open unit, with what to answer and what to publish once it commits.</summary>
internal sealed record StagedReturn(Return Return, ReturnRecordedResponse Response, ReturnCompletedV1 Event);

internal sealed class ReturnOptions
{
    public int RegretWindowDays { get; init; } = ReturnSettings.Default.RegretWindowDays;

    public decimal ApprovalLimit { get; init; } = ReturnSettings.Default.ApprovalLimit;

    public ReturnSettings Settings => new(RegretWindowDays, ApprovalLimit);
}

internal static class ReturnEndpoints
{
    public const string Endpoint = "POST /returns";

    public static IEndpointRouteBuilder MapReturnEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/returns", async (HttpContext http, ReturnRecorder recorder, CancellationToken ct) =>
        {
            if (RequestContext.StoreOf(http.User) is not { } store)
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "The token carries no store");
            }

            var (request, rejection) = await IdempotentRequest.ReadAsync(http, Endpoint);
            return request is null ? rejection! : (await recorder.RecordAsync(store, request, ct)).ToHttp(http);
        }).RequireAuthorization().WithName("RecordReturn");
        return app;
    }
}

/// <summary>Records a return - from the till's HTTP call or from the store's outbox, the same way.</summary>
internal sealed class ReturnRecorder(
    RequestContext context,
    ReturnsDbContext returns,
    SalesDbContext sales,
    SharedDbContext shared,
    CashierDbContext cashier,
    PaymentsDbContext payments,
    StockLedgerDbContext stock,
    ISaleRepository saleRepository,
    IReturnRepository returnRepository,
    ICashSessionRepository sessions,
    IIdempotencyStore idempotency,
    IDbContextOutbox outbox,
    ReturnOptions options,
    TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// One transaction: idempotency key, the return, the refund transactions, the cash
    /// session's expected figures, the stock coming back (sellable or quarantine) and the
    /// ReturnCompletedV1 envelope. Returns of the same sale are serialised by a lock taken
    /// before the history is read.
    /// </summary>
    public Task<ApiOutcome> RecordAsync(StoreId store, IdempotentRequest request, CancellationToken cancellationToken) =>
        RecordAsync(store, request, fromStoreEdge: false, cancellationToken);

    /// <param name="fromStoreEdge">Replayed from a Store Edge outbox: the counter's time is honoured (see <see cref="WhenOf"/>).</param>
    public async Task<ApiOutcome> RecordAsync(StoreId store, IdempotentRequest request, bool fromStoreEdge, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        RecordReturnRequest? body;
        try
        {
            body = JsonSerializer.Deserialize<RecordReturnRequest>(request.Body, Json);
        }
        catch (JsonException ex)
        {
            return ApiOutcome.Fail(StatusCodes.Status400BadRequest, "returns.malformed", ex.Message);
        }

        if (Problems(body) is { } problem) return problem;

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

        var (staged, failure) = await StageAsync(store, body!, asStoreCredit: false, WhenOf(body!, fromStoreEdge, time.GetUtcNow()), cancellationToken);
        if (failure is not null) return failure;
        var responseJson = JsonSerializer.Serialize(staged!.Response, Json);

        try
        {
            await cashier.SaveChangesAsync(cancellationToken);
            await payments.SaveChangesAsync(cancellationToken);
            await stock.SaveChangesAsync(cancellationToken);
            await request.CompleteAsync(idempotency, context.Tenant, StatusCodes.Status201Created, responseJson, cancellationToken);

            outbox.Enroll(returns);
            await outbox.PublishAsync(staged.Event);
            await outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return ApiOutcome.Conflict("returns.duplicate", $"Return {staged.Return.Id} was recorded concurrently.");
        }
        catch (DbUpdateConcurrencyException)
        {
            return ApiOutcome.Conflict("cashier.concurrent_update", "The cash session changed meanwhile; retry with the same Idempotency-Key.", retryAfter: true);
        }

        return ApiOutcome.Ok(StatusCodes.Status201Created, responseJson);
    }

    /// <summary>What makes a return request unusable before anything is read: its shape, and the consumer the NF-e must name.</summary>
    public static ApiOutcome? Problems(RecordReturnRequest? body)
    {
        if (body is null || body.ReturnId == Guid.Empty || body.SaleId == Guid.Empty || body.Items is not { Count: > 0 })
        {
            return ApiOutcome.Fail(StatusCodes.Status400BadRequest, "returns.malformed");
        }

        return ConsumerProblem(body.Consumer);
    }

    /// <summary>
    /// Everything a return changes, staged on the contexts of a unit the caller opened and
    /// will commit, after taking the per-sale lock (ADR-0017). In an exchange
    /// (<paramref name="asStoreCredit"/>) nothing goes back to the original tenders: the
    /// whole return becomes store credit, which the new sale of the same unit spends.
    /// </summary>
    public async Task<(StagedReturn? Staged, ApiOutcome? Failure)> StageAsync(
        StoreId store, RecordReturnRequest body, bool asStoreCredit, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (await returnRepository.ExistsAsync(context.Tenant, ReturnId.From(body.ReturnId), cancellationToken))
        {
            return (null, ApiOutcome.Conflict("returns.duplicate", $"Return {body.ReturnId} already exists under another Idempotency-Key."));
        }

        var sale = await saleRepository.GetByIdAsync(SaleId.From(body.SaleId), cancellationToken);
        if (sale is null || sale.Tenant != context.Tenant) return (null, ApiOutcome.Fail(StatusCodes.Status404NotFound, "returns.sale_not_found"));
        if (sale.Store != store)
        {
            // Cross-store returns need the stock to land where the item is, and the fiscal
            // document under the receiving store's CNPJ: not supported yet, refused explicitly.
            return (null, ApiOutcome.Conflict("returns.other_store", "The sale belongs to another store; return it there."));
        }

        var session = await sessions.GetActiveAsync(store, RegisterId.From(body.RegisterId), cancellationToken);
        if (session is null)
        {
            return (null, ApiOutcome.Conflict("returns.no_open_session", $"Register {body.RegisterId} has no open cash session (ADR-0018)."));
        }

        var history = await returnRepository.LockHistoryAsync(context.Tenant, sale.Id.Value, cancellationToken);
        var built = Build(body, sale, history, session.OperatorId, now);
        if (built.Failure is { } failure) return (null, failure);
        var completed = built.Return!;

        IEnumerable<(PaymentMethod Method, Money Amount, RefundResultRequest? Result)> shares = asStoreCredit
            ? [(PaymentMethod.StoreCredit, completed.Total, null)]
            : completed.RefundPlan().Select(s => (s.Method, s.Amount, body.Refunds?.FirstOrDefault(r => r.PaymentIndex == s.PaymentIndex)));

        var refunds = new List<ReturnRefundResponse>();
        foreach (var (method, amount, result) in shares)
        {
            // Cash comes out of the drawer and store credit is spent in the same unit: both are done. A card waits for its acquirer.
            var confirmed = method is PaymentMethod.Cash or PaymentMethod.StoreCredit || result?.Confirmed == true;
            var tef = result is { AcquirerNsu: { } nsu, TefTransactionId: { } id } ? new TefReference(nsu, id, result.AuthorizationCode) : null;

            var transaction = PaymentTransaction.RefundForReturn(
                sale.Tenant, session.BusinessDate, completed.Id.Value, method, amount, tef, confirmed, now);
            if (transaction.IsFailure) return (null, ApiOutcome.From(transaction.Error));
            payments.Transactions.Add(transaction.Value);

            if (confirmed)
            {
                var drawer = session.RecordRefund(method, amount);
                if (drawer.IsFailure) return (null, ApiOutcome.From(drawer.Error));
            }

            refunds.Add(new ReturnRefundResponse(StoredCodes.PaymentMethods[method], amount.Amount, confirmed ? "refunded" : "refund_failed"));
        }

        stock.Movements.AddRange(completed.Items.Select(i => StockMovement.ForReturn(
            completed.Tenant, store, session.BusinessDate, completed.Id.Value, i.Product, i.Quantity, i.ToQuarantine, now)));

        await returnRepository.AddAsync(completed, session.BusinessDate, session.Id.Value, cancellationToken);

        var response = new ReturnRecordedResponse(completed.Id.Value, sale.Id.Value, completed.Total.Amount, refunds);
        return (new StagedReturn(completed, response, ToIntegrationEvent(completed, store, session.BusinessDate, refunds, body.Consumer!, now)), null);
    }

    private (Return? Return, ApiOutcome? Failure) Build(RecordReturnRequest body, Sale sale, ReturnHistory history, Guid operatorId, DateTimeOffset now)
    {
        var recorded = ReturnAtCounter.Record(
            ReturnId.From(body.ReturnId), sale, history, operatorId,
            body.Items.Select(i => new CountedItem(i.SaleLine, i.Quantity, i.Reason)),
            body.ApprovedBy, body.ExchangeId, options.Settings, now);
        return recorded.IsFailure ? (null, ApiOutcome.From(recorded.Error)) : (recorded.Value, null);
    }

    /// <summary>
    /// When the return happened. A till calling the cloud directly is answered now, so now
    /// it is. A Store Edge syncing its outbox may be days late: the counter's time is what
    /// the regret window is measured against, never later than now (a clock ahead of the
    /// cloud's is not trusted to extend the window).
    /// </summary>
    public static DateTimeOffset WhenOf(RecordReturnRequest body, bool fromStoreEdge, DateTimeOffset now) =>
        fromStoreEdge && body.ReturnedAt is { } at && at < now ? at : now;

    /// <summary>The counterparty the return NF-e needs, checked the way the Store Edge checks it (<see cref="Counterparty"/>).</summary>
    private static ApiOutcome? ConsumerProblem(ReturnConsumerRequest? c) =>
        Counterparty.ProblemOf(c is null ? null : new Counterparty(c.Cpf, c.Name, c.Street, c.Number, c.District, c.CityCode, c.City, c.State, c.ZipCode))
            is { } error ? ApiOutcome.From(error) : null;

    private static ReturnCompletedV1 ToIntegrationEvent(
        Return completed, StoreId store, BusinessDate businessDate, IReadOnlyList<ReturnRefundResponse> refunds, ReturnConsumerRequest consumer,
        DateTimeOffset now) => new(
        Guid.CreateVersion7(),
        completed.Tenant.Value,
        completed.Id.Value,
        store.Value,
        businessDate.Value,
        completed.SaleId,
        completed.SaleKey.ToString(),
        completed.ExchangeId,
        completed.Currency.ToString(),
        completed.Total.Amount,
        completed.CompletedAt ?? now,
        [.. completed.Items.Select(i => new ReturnCompletedV1.Item(
            i.SaleLine, i.Product.Value, i.Quantity.Value, ReturnAtCounter.CodeOf(i.Reason), i.ToQuarantine, i.Refund.Amount))],
        [.. refunds.Select(r => new ReturnCompletedV1.Refund(r.Method, r.Amount, r.Status))],
        new ReturnCompletedV1.ConsumerData(
            consumer.Cpf, consumer.Name, consumer.Street, consumer.Number, consumer.District, consumer.CityCode, consumer.City, consumer.State, consumer.ZipCode));
}
