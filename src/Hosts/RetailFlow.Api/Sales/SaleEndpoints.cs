using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using RetailFlow.Api.ErrorHandling;
using RetailFlow.Api.Idempotency;
using RetailFlow.Api.Tenancy;
using RetailFlow.Cashier;
using RetailFlow.Cashier.Persistence;
using RetailFlow.Contracts.Sales;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Payments;
using RetailFlow.Payments.Persistence;
using RetailFlow.Platform.Persistence;
using RetailFlow.Sales;
using RetailFlow.Sales.Persistence;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.Results;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StockLedger;
using RetailFlow.StockLedger.Persistence;
using RetailFlow.StoreCatalog.Pricing;
using Wolverine.EntityFrameworkCore;

namespace RetailFlow.Api.Sales;

internal sealed record AppliedPromotionRequest(string RuleId, decimal Discount);

/// <summary>What the till's price resolver decided for the line - stored as its pricing_context.</summary>
internal sealed record PricingRequest(string UnitPriceRuleId, IReadOnlyList<AppliedPromotionRequest>? Promotions = null);

internal sealed record SaleLineRequest(string Product, decimal Quantity, decimal UnitPrice, decimal Discount = 0m, PricingRequest? Pricing = null);

/// <summary>An item taken off the cart at the till, with its reason: recorded as a cancelled line, for audit.</summary>
internal sealed record VoidedLineRequest(string Product, decimal Quantity, decimal UnitPrice, string Reason);

internal sealed record SalePaymentRequest(
    string Method, decimal Amount, string? AcquirerNsu = null, string? TefTransactionId = null, string? AuthorizationCode = null);

/// <summary>
/// A sale as the till sends it: the cart lives at the till (Fase 4, ADR-0029), so the
/// cloud receives the finished basket, priced, with its tenders - and with the till's own
/// sale id and register sequence, which is what makes it the same sale on every retry.
/// </summary>
internal sealed record RecordSaleRequest(
    Guid SaleId,
    string RegisterId,
    long Sequence,
    IReadOnlyList<SaleLineRequest> Lines,
    IReadOnlyList<SalePaymentRequest> Payments,
    decimal Discount = 0m,
    IReadOnlyList<VoidedLineRequest>? Voids = null);

internal sealed record SaleRecordedResponse(Guid SaleId, string TransactionKey, decimal Total, decimal Change, string Currency);

/// <summary>A sale staged on an open unit, with what to answer and what to publish once it commits.</summary>
internal sealed record StagedSale(Sale Sale, SaleRecordedResponse Response, SaleCompletedV1 Event);

internal static class SaleEndpoints
{
    public const string Endpoint = "POST /sales";

    public static IEndpointRouteBuilder MapSaleEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/sales", async (HttpContext http, SaleRecorder recorder, CancellationToken ct) =>
        {
            if (RequestContext.StoreOf(http.User) is not { } store)
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "The token carries no store");
            }

            var (request, rejection) = await IdempotentRequest.ReadAsync(http, Endpoint);
            return request is null ? rejection! : (await recorder.RecordAsync(store, request, ct)).ToHttp(http);
        }).RequireAuthorization().WithName("RecordSale");
        return app;
    }
}

/// <summary>Records a sale - from the till's HTTP call or from the store's outbox, the same way.</summary>
internal sealed class SaleRecorder(
    RequestContext context,
    SalesDbContext sales,
    SharedDbContext shared,
    CashierDbContext cashier,
    PaymentsDbContext payments,
    StockLedgerDbContext stock,
    ISaleRepository saleRepository,
    ICashSessionRepository sessions,
    IIdempotencyStore idempotency,
    IDbContextOutbox outbox,
    TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// One transaction for everything the sale changes: the idempotency key, the sale, its
    /// payments, its stock movements, the cash session's expected figures and the outbox
    /// envelope of SaleCompletedV1. Either all of it is there, or none of it is - so a retry
    /// either replays the stored response or does the whole thing for the first time.
    /// </summary>
    public async Task<ApiOutcome> RecordAsync(StoreId store, IdempotentRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        RecordSaleRequest? body;
        try
        {
            body = JsonSerializer.Deserialize<RecordSaleRequest>(request.Body, Json);
        }
        catch (JsonException ex)
        {
            return ApiOutcome.Fail(StatusCodes.Status400BadRequest, "sales.malformed", ex.Message);
        }

        if (body is null || body.SaleId == Guid.Empty || body.Lines is null || body.Payments is null)
        {
            return ApiOutcome.Fail(StatusCodes.Status400BadRequest, "sales.malformed");
        }

        await using var unit = await SharedTransaction.BeginAsync(sales, cancellationToken);
        unit.Join(shared);
        unit.Join(cashier);
        unit.Join(payments);
        unit.Join(stock);

        if (await request.BeginAsync(idempotency, context.Tenant, cancellationToken) is { } shortCircuit)
        {
            return shortCircuit;
        }

        var (staged, failure) = await StageAsync(store, body, null, time.GetUtcNow(), cancellationToken);
        if (failure is not null) return failure;
        var responseJson = JsonSerializer.Serialize(staged!.Response, Json);

        try
        {
            await cashier.SaveChangesAsync(cancellationToken);
            await payments.SaveChangesAsync(cancellationToken);
            await stock.SaveChangesAsync(cancellationToken);
            await request.CompleteAsync(idempotency, context.Tenant, StatusCodes.Status201Created, responseJson, cancellationToken);

            // The envelope is written on the sales context's connection, inside this same
            // transaction; SaveChangesAndFlushMessagesAsync saves the sale, commits, and only
            // then hands the message to RabbitMQ.
            outbox.Enroll(sales);
            await outbox.PublishAsync(staged.Event);
            await outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return ApiOutcome.Conflict("sales.duplicate_transaction", $"Sale {staged.Sale.Key} was recorded concurrently under another Idempotency-Key.");
        }
        catch (DbUpdateConcurrencyException)
        {
            return ApiOutcome.Conflict("cashier.concurrent_update", "The cash session changed meanwhile; retry with the same Idempotency-Key.", retryAfter: true);
        }

        return ApiOutcome.Ok(StatusCodes.Status201Created, responseJson);
    }

    /// <summary>
    /// Everything a sale changes, staged on the contexts of a unit the caller opened and
    /// will commit: the sale, its payments, its stock movements and the cash session's
    /// expected figures. The exchange stages a sale this way next to its return, so the
    /// two commit together or not at all.
    /// </summary>
    public async Task<(StagedSale? Staged, ApiOutcome? Failure)> StageAsync(
        StoreId store, RecordSaleRequest body, Guid? exchangeId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var session = await sessions.GetActiveAsync(store, RegisterId.From(body.RegisterId), cancellationToken);
        if (session is null)
        {
            return (null, ApiOutcome.Conflict("sales.no_open_session", $"Register {body.RegisterId} has no open cash session (ADR-0018)."));
        }

        var built = Build(body, session, exchangeId, now);
        if (built.IsFailure) return (null, ApiOutcome.From(built.Error));
        var sale = built.Value;

        foreach (var (method, amount) in IntoTheDrawer(sale))
        {
            var recorded = session.RecordPayment(method, amount);
            if (recorded.IsFailure) return (null, ApiOutcome.From(recorded.Error));
        }

        foreach (var tender in sale.Payments)
        {
            var transaction = PaymentTransaction.ApprovedForSale(
                sale.Tenant, sale.BusinessDate, sale.Id.Value, tender.Method, tender.Amount, tender.Tef, now);
            if (transaction.IsFailure) return (null, ApiOutcome.From(transaction.Error));
            payments.Transactions.Add(transaction.Value);
        }

        stock.Movements.AddRange(sale.Lines.Where(l => !l.Cancelled).Select(l =>
            StockMovement.ForSale(sale.Tenant, sale.Store, sale.BusinessDate, sale.Id.Value, l.Product, l.Quantity, now)));

        // The natural key, checked explicitly: on a partitioned table Postgres reports the
        // partition's generated constraint name, so a violation cannot be told apart by name.
        // The unique index stays as the backstop for two first attempts racing.
        if (await saleRepository.GetByKeyAsync(sale.Key, cancellationToken) is not null)
        {
            return (null, ApiOutcome.Conflict("sales.duplicate_transaction", $"Sale {sale.Key} already exists under another Idempotency-Key."));
        }

        await saleRepository.AddAsync(sale, cancellationToken);

        var response = new SaleRecordedResponse(sale.Id.Value, sale.Key.ToString(), sale.Total.Amount, sale.Change.Amount, sale.Currency.ToString());
        return (new StagedSale(sale, response, ToIntegrationEvent(sale, now)), null);
    }

    private static Result<Sale> Build(RecordSaleRequest body, CashSession session, Guid? exchangeId, DateTimeOffset now)
    {
        var started = Sale.Start(SaleId.From(body.SaleId), session, body.Sequence, now, exchangeId);
        if (started.IsFailure) return started;
        var sale = started.Value;
        var currency = sale.Currency;

        try
        {
            foreach (var line in body.Lines)
            {
                var pricing = line.Pricing is null ? null : new PricingContext(
                    line.Pricing.UnitPriceRuleId,
                    [.. (line.Pricing.Promotions ?? []).Select(p => new AppliedPromotion(p.RuleId, p.Discount))],
                    [PriceResolver.LowestPriceRule.ToString()]);
                var added = sale.AddLine(new ProductCode(line.Product), Quantity.Of(line.Quantity),
                    UnitPrice.Of(line.UnitPrice, currency), new Money(line.Discount, currency), pricing);
                if (added.IsFailure) return Result.Failure<Sale>(added.Error);
            }

            foreach (var voided in body.Voids ?? [])
            {
                var line = sale.AddLine(new ProductCode(voided.Product), Quantity.Of(voided.Quantity), UnitPrice.Of(voided.UnitPrice, currency));
                if (line.IsFailure) return Result.Failure<Sale>(line.Error);
                var cancelled = sale.CancelLine(line.Value.Number, voided.Reason);
                if (cancelled.IsFailure) return Result.Failure<Sale>(cancelled.Error);
            }

            if (body.Discount > 0m)
            {
                var discounted = sale.ApplyDiscount(new Money(body.Discount, currency));
                if (discounted.IsFailure) return Result.Failure<Sale>(discounted.Error);
            }

            foreach (var payment in body.Payments)
            {
                if (!TryParseMethod(payment.Method, out var method))
                {
                    return Result.Failure<Sale>(Error.Validation("sales.unknown_method", $"Unknown payment method '{payment.Method}'."));
                }

                var tef = payment.AcquirerNsu is null || payment.TefTransactionId is null
                    ? null
                    : new TefReference(payment.AcquirerNsu, payment.TefTransactionId, payment.AuthorizationCode);
                var paid = sale.AddPayment(method, new Money(payment.Amount, currency), tef);
                if (paid.IsFailure) return Result.Failure<Sale>(paid.Error);
            }
        }
        catch (ArgumentException ex)
        {
            // Value objects refuse what NF-e would refuse (negative money, 5 decimals of quantity...).
            return Result.Failure<Sale>(Error.Validation("sales.invalid_value", ex.Message));
        }

        var completed = sale.Complete(now);
        return completed.IsFailure ? Result.Failure<Sale>(completed.Error) : sale;
    }

    /// <summary>
    /// What the drawer actually keeps per method: cash is the tendered amount minus the
    /// change handed back. The blind count compares against these figures.
    /// </summary>
    private static IEnumerable<(PaymentMethod Method, Money Amount)> IntoTheDrawer(Sale sale)
    {
        var change = sale.Change;
        foreach (var group in sale.Payments.GroupBy(p => p.Method))
        {
            var total = group.Aggregate(Money.Zero(sale.Currency), (acc, p) => acc + p.Amount);
            if (group.Key == PaymentMethod.Cash) total -= change;
            if (total.Amount > 0m) yield return (group.Key, total);
        }
    }

    private static bool TryParseMethod(string? code, out PaymentMethod method)
    {
        var match = StoredCodes.PaymentMethods.Where(kv => string.Equals(kv.Value, code, StringComparison.OrdinalIgnoreCase)).Select(kv => (KeyValuePair<PaymentMethod, string>?)kv).FirstOrDefault();
        method = match?.Key ?? default;
        return match is not null;
    }

    private static SaleCompletedV1 ToIntegrationEvent(Sale sale, DateTimeOffset now) => new(
        Guid.CreateVersion7(),
        sale.Tenant.Value,
        sale.Id.Value,
        sale.Store.Value,
        sale.BusinessDate.Value,
        sale.Register.Value,
        sale.Sequence,
        sale.Session.Value,
        sale.Currency.ToString(),
        sale.Gross.Amount,
        (sale.LineDiscounts + sale.SaleDiscount).Amount,
        sale.Total.Amount,
        sale.CompletedAt ?? now,
        [.. sale.Lines.Where(l => !l.Cancelled).Select(l => new SaleCompletedV1.Line(
            l.Number, l.Product.Value, l.Quantity.Value, l.UnitPrice.Value, (l.LineDiscount + l.AllocatedDiscount).Amount, l.Net.Amount))],
        [.. sale.Payments.Select(p => new SaleCompletedV1.Tender(
            StoredCodes.PaymentMethods[p.Method], p.Amount.Amount, p.Tef?.AcquirerNsu, p.Tef?.ConcentratorTransactionId))],
        sale.ExchangeId);
}
