using RetailFlow.Telemetry;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using RetailFlow.Cashier;
using RetailFlow.Coordination.EventualConsistency;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Taxation;
using RetailFlow.Payments;
using RetailFlow.Sales;
using RetailFlow.Sales.Events;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreCatalog.Pricing;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Customers;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Peripherals;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Storage;
using RetailFlow.StoreEdge.Tef;

namespace RetailFlow.StoreEdge.LocalApi;

/// <summary>Opening a till. <see cref="Pin"/> is checked against the roster (ADR-0038) and never leaves the store.</summary>
internal sealed record OpenSessionRequest(Guid SessionId, string RegisterId, Guid OperatorId, DateOnly BusinessDate, decimal OpeningFloat, string? Pin = null);

internal sealed record VerifyOperatorRequest(string Matricula, string Pin, string? Role = null);

internal sealed record VerifiedOperatorResponse(Guid OperatorId, string Matricula, string Name, IReadOnlyList<string> Roles);

internal sealed record CartLineRequest(string Product, decimal Quantity);

internal sealed record TenderRequest(string Method, decimal Amount, string? AcquirerNsu = null, string? TefTransactionId = null, string? AuthorizationCode = null);

/// <summary>The cart as the till holds it (ADR-0029: the cart lives at the till, not at the Edge).</summary>
/// <summary>An item the operator took off the cart before paying, and why: kept with the sale for its audit trail.</summary>
internal sealed record VoidedLineRequest(string Product, decimal Quantity, string Reason);

internal sealed record CheckoutRequest(
    Guid SaleId, string RegisterId, IReadOnlyList<CartLineRequest> Lines, IReadOnlyList<TenderRequest> Payments, string? ConsumerCpf = null,
    IReadOnlyList<VoidedLineRequest>? Voids = null);

internal sealed record CashSessionOpenResponse(Guid SessionId, string RegisterId, Guid OperatorId, DateOnly BusinessDate, string Status);

internal sealed record TefAuthorizeRequest(Guid Key, string Method, decimal Amount);

/// <summary>The cart to price, as the till holds it - nothing is reserved or written.</summary>
internal sealed record QuoteRequest(IReadOnlyList<CartLineRequest> Lines);

internal sealed record QuoteLine(int Number, string Product, string Description, string Unit, decimal Quantity, decimal UnitPrice, decimal Gross, decimal Discount, decimal Net, IReadOnlyList<string> Promotions);

internal sealed record QuoteResponse(IReadOnlyList<QuoteLine> Lines, decimal Gross, decimal Discount, decimal Total, IReadOnlyList<string> Unpriced);

internal sealed record ProductHit(string Code, string Description, string? Gtin, string Unit, decimal? UnitPrice);

internal sealed record CheckoutResponse(
    Guid SaleId, string TransactionKey, decimal Total, decimal Change, string AccessKey, string Emission, string? Protocol, string QrCode, string ConsultationUrl);

/// <summary>A sale priced, completed and issued, not yet written: the till's answer and the cloud's payload ready.</summary>
internal sealed record PreparedSale(Sale Sale, CheckoutResponse Receipt, string Response, string CloudPayload);

/// <summary>
/// C4 "Local API": the POS App's only contract. The same with the link up or down - there
/// is deliberately no "online/offline" endpoint, and nothing here asks whether the cloud is
/// reachable. Whether SEFAZ answered decides only the emission type, inside Fiscal.
///
/// The checkout is the composition the Edge's modules are not allowed to do themselves
/// (ADR-0029): Sales does not call Fiscal, Fiscal does not read Sales' tables - this
/// endpoint passes data between them.
/// </summary>
internal static class LocalApiEndpoints
{
    public const string SaleCompletedType = "sale.completed.v1";
    public const string SessionOpenedType = "cash_session.opened.v1";
    public const string SessionClosedType = Cashier.ForgottenTills.ClosedType;
    public const string ReturnCompletedType = "return.completed.v1";
    public const string ExchangeCompletedType = "exchange.completed.v1";

    public static IEndpointRouteBuilder MapLocalApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health/live", () => Results.Ok());

        var api = app.MapGroup("/local/v1");
        api.MapPost("/operators/verify", VerifyOperatorAsync);
        api.MapPost("/cash-sessions", async (OpenSessionRequest body, CashDesk desk, CancellationToken ct) => ToResult(await desk.OpenAsync(body, ct)));
        api.MapGet("/registers/{registerId}/session", ActiveSessionAsync);
        api.MapPost("/cash-sessions/{sessionId:guid}/movements", async (Guid sessionId, CashMovementRequest body, CashDrawer drawer, CancellationToken ct) => ToResult(await drawer.MoveAsync(sessionId, body, ct)));
        api.MapPost("/cash-sessions/{sessionId:guid}/closing", async (Guid sessionId, CashDrawer drawer, CancellationToken ct) => ToResult(await drawer.BeginClosingAsync(sessionId, ct)));
        api.MapPost("/cash-sessions/{sessionId:guid}/count", async (Guid sessionId, CashCountRequest body, CashDrawer drawer, CancellationToken ct) => ToResult(await drawer.CountAsync(sessionId, body, ct)));
        api.MapPost("/cash-sessions/{sessionId:guid}/close", async (Guid sessionId, CashCloseRequest body, CashDrawer drawer, CancellationToken ct) => ToResult(await drawer.CloseAsync(sessionId, body, ct)));
        api.MapGet("/prices/{product}", Price);
        api.MapGet("/status", StoreStatus.GetAsync);
        api.MapGet("/products", FindProducts);
        api.MapPost("/quote", Quote);
        api.MapPost("/tef/authorize", AuthorizeTefAsync);
        api.MapPost("/sales", async (CheckoutRequest body, Checkout checkout, CancellationToken ct) => ToResult(await checkout.RunAsync(body, ct)));
        api.MapPost("/sales/{saleId:guid}/print", (Guid saleId, bool? drawer, ReceiptDesk desk, CancellationToken ct) => desk.PrintAsync(saleId, drawer == true, ct));
        api.MapGet("/sales/{saleId:guid}/qrcode.svg", (Guid saleId, ReceiptDesk desk, CancellationToken ct) => desk.QrCodeAsync(saleId, ct));
        api.MapGet("/sales/lookup", (string? q, ReturnCounter counter, CancellationToken ct) => counter.LookupAsync(q, ct));
        api.MapPost("/returns/preview", (ReturnRequest body, ReturnCounter counter, CancellationToken ct) => counter.PreviewAsync(body, ct));
        api.MapPost("/tef/refund", (TefRefundBody body, ReturnCounter counter, CancellationToken ct) => counter.RefundAsync(body, ct));
        api.MapPost("/returns", async (ReturnRequest body, ReturnDesk desk, CancellationToken ct) => ToResult(await desk.RunAsync(body, ct)));
        api.MapPost("/exchanges", async (ExchangeRequest body, ExchangeDesk desk, CancellationToken ct) => ToResult(await desk.RunAsync(body, ct)));
        api.MapPost("/customers/lookup", async (CustomerLookupRequest body, CustomerDesk desk, CancellationToken ct) => ToResult(await desk.LookupAsync(body, ct)));
        return app;
    }

    /// <summary>
    /// Matrícula and PIN against the store's roster (ADR-0038), for the till's sign-in, the
    /// manager's authorization and unlocking the screen. 409 operators.no_roster: this store
    /// never got a roster, the till goes on by matrícula alone.
    /// </summary>
    internal static async Task<IResult> VerifyOperatorAsync(VerifyOperatorRequest body, OperatorRoster roster, CancellationToken ct)
    {
        var verdict = await roster.VerifyAsync(body.Matricula, body.Pin, body.Role, ct);
        if (verdict.Check == OperatorCheck.NoRoster)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "operators.no_roster",
                detail: "This store has not received its operators yet; the till signs in by matrícula.");
        }

        if (OperatorRefusal.Of(verdict) is { } refused) return ToResult(refused);
        var o = verdict.Operator!;
        return Results.Ok(new VerifiedOperatorResponse(o.Id, o.Matricula, o.Name, o.Roles));
    }

    private static IResult ToResult(LocalOutcome outcome) => outcome.Json is { } json
        ? Results.Content(json, "application/json", statusCode: outcome.Status)
        : Results.Problem(statusCode: outcome.Status, title: outcome.Title, detail: outcome.Detail);

    /// <summary>
    /// The register's open session, so a till that lost its screen (a reload, another browser)
    /// picks it up instead of being refused a second one. The till only resumes it for the
    /// operator who opened it.
    /// </summary>
    internal static async Task<IResult> ActiveSessionAsync(string registerId, EdgeCashSessions sessions, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(registerId)) return Results.NotFound();
        if (await sessions.GetActiveAsync(RegisterId.From(registerId.Trim()), null, ct) is not { } loaded) return Results.NotFound();

        var session = loaded.Session;
        return Results.Ok(new CashSessionOpenResponse(
            session.Id.Value, session.Register.Value, session.OperatorId, session.BusinessDate.Value, session.Status.ToString().ToLowerInvariant()));
    }

    private static IResult Price(string product, EdgeCatalog catalog, IOptions<EdgeOptions> options, TimeProvider time)
    {
        var priced = catalog.Price([new CartLine(1, new ProductCode(product), Quantity.Of(1))], options.Value.Store, time.GetUtcNow(), Currency.BRL);
        if (!priced.IsComplete) return Results.NotFound();
        var line = priced.Lines.Single();
        var info = catalog.Product(product);
        return Results.Ok(new { product, description = info?.Description, unitPrice = line.UnitPrice.Value, rule = line.Context.UnitPriceRuleId });
    }

    /// <summary>The till's lookup: a scanned GTIN, a typed code, or words of the name.</summary>
    internal static IResult FindProducts(string? q, EdgeCatalog catalog, IOptions<EdgeOptions> options, TimeProvider time)
    {
        var found = catalog.Find(q ?? string.Empty, limit: 20);

        // Priced one by one: a product without a valid price is still listed, so the till can say why it cannot be sold.
        var now = time.GetUtcNow();
        return Results.Ok(found.Select(p =>
        {
            var priced = catalog.Price([new CartLine(1, new ProductCode(p.Code), Quantity.Of(1))], options.Value.Store, now, Currency.BRL);
            return new ProductHit(p.Code, p.Description, p.Gtin, p.Unit, priced.IsComplete ? priced.Lines[0].UnitPrice.Value : null);
        }).ToList());
    }

    /// <summary>
    /// Prices the whole cart the way the checkout will (ADR-0034): quantity prices, buy-x-pay-y
    /// and combos only show up across lines, so the till asks after every change instead of
    /// adding up unit prices itself.
    /// </summary>
    internal static IResult Quote(QuoteRequest body, EdgeCatalog catalog, IOptions<EdgeOptions> options, TimeProvider time)
    {
        if (body?.Lines is null || body.Lines.Any(l => string.IsNullOrWhiteSpace(l.Product) || l.Quantity <= 0m))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "sales.malformed_cart");
        }

        var priced = catalog.Price([.. body.Lines.Select((l, i) => new CartLine(i + 1, new ProductCode(l.Product), Quantity.Of(l.Quantity)))], options.Value.Store, time.GetUtcNow(), Currency.BRL);
        var lines = priced.Lines.Select(l =>
        {
            var info = catalog.Product(l.Product.Value);
            return new QuoteLine(l.Number, l.Product.Value, info?.Description ?? l.Product.Value, info?.Unit ?? "UN", l.Quantity.Value,
                l.UnitPrice.Value, l.Gross.Amount, l.Discount.Amount, l.Net.Amount, [.. l.Context.Promotions.Select(p => p.RuleId)]);
        }).ToList();

        var unpriced = priced.Unpriced.Select(p => p.Value)
            .Concat(lines.Where(l => catalog.Product(l.Product) is null).Select(l => l.Product))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return Results.Ok(new QuoteResponse(lines, lines.Sum(l => l.Gross), lines.Sum(l => l.Discount), lines.Sum(l => l.Net), unpriced));
    }

    internal static async Task<IResult> AuthorizeTefAsync(TefAuthorizeRequest body, TefAdapter tef, DiskSpace disk, CancellationToken ct)
    {
        // Never charge a card for a sale the store could not write.
        if (disk.Refuses) return DiskSpace.Refusal();
        try
        {
            var reference = await tef.AuthorizeAsync(new TefRequest(IdempotencyKey.From(body.Key), new Money(body.Amount, Currency.BRL), body.Method), ct);
            return Results.Ok(reference);
        }
        catch (TefDeclinedException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status402PaymentRequired, title: "Card not accepted", detail: ex.Message);
        }
    }

}

/// <summary>What a Local API operation concluded: a JSON body, or a problem.</summary>
internal sealed record LocalOutcome(int Status, string? Json, string? Title = null, string? Detail = null)
{
    public static LocalOutcome Ok(string json, int status) => new(status, json);

    public static LocalOutcome Fail(int status, string title, string? detail = null) => new(status, null, title, detail);

    /// <summary>A domain error as the till sees it: a conflict with the state, something not found, or a refusal.</summary>
    public static LocalOutcome From(RetailFlow.SharedKernel.Results.Error error) => Fail(
        error.Type switch
        {
            RetailFlow.SharedKernel.Results.ErrorType.Conflict => StatusCodes.Status409Conflict,
            RetailFlow.SharedKernel.Results.ErrorType.NotFound => StatusCodes.Status404NotFound,
            RetailFlow.SharedKernel.Results.ErrorType.Forbidden => StatusCodes.Status403Forbidden,
            _ => StatusCodes.Status422UnprocessableEntity,
        },
        error.Code,
        error.Message);
}

/// <summary>Opens a register's cash session and tells the cloud, in one SQLite transaction.</summary>
internal sealed class CashDesk(
    EdgeCashSessions sessions, LocalOutbox outbox, LocalDatabase db, IOptions<EdgeOptions> options, TimeProvider time, OperatorRoster? operators = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<LocalOutcome> OpenAsync(OpenSessionRequest body, CancellationToken ct = default)
    {
        // The till opens in the name of someone on the roster, with their PIN (ADR-0038).
        if (operators is not null && OperatorRefusal.Of(await operators.VerifyAsync(body.OperatorId, body.Pin, ct: ct)) is { } refused) return refused;
        body = body with { Pin = null };

        var edge = options.Value;
        var session = CashSession.Open(CashSessionId.From(body.SessionId), edge.Tenant, edge.Store, RegisterId.From(body.RegisterId),
            body.OperatorId, BusinessDate.From(body.BusinessDate), new Money(body.OpeningFloat, Currency.BRL), time.GetUtcNow());

        await using var connection = await db.OpenAsync(ct);
        await using var tx = connection.BeginTransaction();
        try
        {
            await sessions.AddAsync(session, tx, ct);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19) // constraint
        {
            return LocalOutcome.Fail(StatusCodes.Status409Conflict, "cashier.register_busy", $"Register {body.RegisterId} already has an active session");
        }

        await outbox.EnqueueAsync(Checkout.Message(edge, body.SessionId, LocalApiEndpoints.SessionOpenedType, JsonSerializer.Serialize(body, Json), time), tx, ct);
        await tx.CommitAsync(ct);
        return LocalOutcome.Ok(JsonSerializer.Serialize(body, Json), StatusCodes.Status201Created);
    }

}

/// <summary>
/// The checkout - the composition the Edge's modules are not allowed to do themselves
/// (ADR-0029): Sales does not call Fiscal and Fiscal does not read Sales' tables; this
/// class passes data between them.
/// </summary>
internal sealed class Checkout(
    EdgeSales sales,
    EdgeCustomers customers,
    EdgeCashSessions sessions,
    EdgeCatalog catalog,
    NfceEmitter emitter,
    EdgeFiscalDocuments fiscalDocuments,
    FiscalSettings fiscal,
    LocalOutbox outbox,
    LocalDatabase db,
    IOptions<EdgeOptions> options,
    TimeProvider time,
    DiskSpace? disk = null,
    TefAdapter? tef = null)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Price the cart from the replica, build and complete the sale, issue the NFC-e (normal
    /// or contingency), then record sale, cash figures and the outbox message in one SQLite
    /// transaction. The same sale id twice returns the first answer - the till retries.
    /// </summary>
    public async Task<LocalOutcome> RunAsync(CheckoutRequest body, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        var started = time.GetTimestamp();
        using var activity = BusinessMetrics.Activities.StartActivity("checkout");
        activity?.SetTag("sale.id", body.SaleId); // on the span, never on a metric label
        if (await sales.ResponseOfAsync(body.SaleId, ct) is { } recorded)
        {
            return LocalOutcome.Ok(recorded, StatusCodes.Status200OK);
        }

        // A recorded sale still answers above; a new one is refused before its NFC-e takes a number.
        if (disk?.Refuses == true)
        {
            return LocalOutcome.Fail(StatusCodes.Status507InsufficientStorage, DiskSpace.Full, "The store server's disk is almost full: no new sale until space is freed.");
        }

        var register = RegisterId.From(body.RegisterId);
        if (await sessions.GetActiveAsync(register, null, ct) is not { } loaded)
        {
            return LocalOutcome.Fail(StatusCodes.Status409Conflict, "sales.no_open_session");
        }

        var (prepared, failure) = await PrepareAsync(body, loaded.Session, exchangeId: null, ct);
        if (prepared is null) return failure!;

        // Sale, cash figures, its card captures and the message to the cloud: together or not at all.
        try
        {
            await using var connection = await db.OpenAsync(ct);
            await using var tx = connection.BeginTransaction();
            await SettleTefAsync(prepared, tx, ct);
            await sessions.SaveAsync(loaded.Session, loaded.Version, tx, ct);
            await sales.AddAsync(prepared.Sale, prepared.Response, tx, ct);
            await outbox.EnqueueAsync(Message(options.Value, prepared.Sale.Id.Value, LocalApiEndpoints.SaleCompletedType, prepared.CloudPayload, time), tx, ct);
            if (body.ConsumerCpf is { } cpf) await customers.ForgetAsync(CustomerDesk.Digits(cpf), tx, ct); // the card leaves with its sale (ADR-0027)
            await tx.CommitAsync(ct);
        }
        catch (TefCaptureUnavailableException ex)
        {
            return LocalOutcome.Fail(StatusCodes.Status409Conflict, ex.Code, ex.Message);
        }

        BusinessMetrics.SaleClosed(time.GetElapsedTime(started), prepared.Receipt.Emission);
        activity?.SetTag("fiscal.key", prepared.Receipt.AccessKey);
        return LocalOutcome.Ok(prepared.Response, StatusCodes.Status201Created);
    }

    /// <summary>
    /// Everything of a sale that happens before it is written: priced from the replica,
    /// built and completed on <paramref name="session"/> (whose figures it moves, for the
    /// caller to save), and its NFC-e issued - normal or contingency. Nothing is written
    /// here but the register's sequence and the fiscal document, so a caller composing the
    /// sale with something else (an exchange) writes both in its own transaction.
    /// </summary>
    public async Task<(PreparedSale? Prepared, LocalOutcome? Failure)> PrepareAsync(
        CheckoutRequest body, CashSession session, Guid? exchangeId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(session);
        var edge = options.Value;
        var register = session.Register;
        var now = time.GetUtcNow();
        var priced = catalog.Price([.. body.Lines.Select((l, i) => new CartLine(i + 1, new ProductCode(l.Product), Quantity.Of(l.Quantity)))], edge.Store, now, Currency.BRL);
        if (!priced.IsComplete)
        {
            return (null, LocalOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "sales.unpriced",
                "No valid price for: " + string.Join(", ", priced.Unpriced.Select(p => p.Value))));
        }

        // A price can arrive without its product: the cloud holds back products with no tax
        // classification, and the NFC-e cannot be issued without one.
        var unknown = priced.Lines.Select(l => l.Product.Value).Where(code => catalog.Product(code) is null).Distinct(StringComparer.Ordinal).ToList();
        if (unknown.Count > 0)
        {
            return (null, LocalOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "sales.not_in_replica",
                "Not sellable at this store yet (no tax classification from the ERP): " + string.Join(", ", unknown)));
        }

        // SQLite has one writer, and other tills are waiting on it: no write transaction is
        // held across the NFC-e issuance (which writes its own rows and may wait on SEFAZ).
        // The register's sequence is reserved in a short transaction of its own; a sale that
        // fails afterwards leaves a gap in the register's count - not a fiscal number, and
        // the natural key only needs it to be unique.
        long sequence;
        await using (var reserve = await db.OpenAsync(ct))
        await using (var reserveTx = reserve.BeginTransaction())
        {
            sequence = await sales.NextSequenceAsync(register, reserveTx, ct);
            await reserveTx.CommitAsync(ct);
        }

        var sale = Sale.Start(SaleId.From(body.SaleId), session, sequence, now, exchangeId);
        if (sale.IsFailure) return (null, Fail(sale.Error));
        foreach (var line in priced.Lines)
        {
            var added = sale.Value.AddPricedLine(line);
            if (added.IsFailure) return (null, Fail(added.Error));
        }

        // Items taken off the cart: recorded as cancelled lines with their reason, priced as
        // the shelf priced them (zero if it no longer does) - they move no money.
        foreach (var voided in body.Voids ?? [])
        {
            if (voided.Quantity <= 0m || string.IsNullOrWhiteSpace(voided.Reason) || string.IsNullOrWhiteSpace(voided.Product))
            {
                return (null, LocalOutcome.Fail(StatusCodes.Status400BadRequest, "sales.invalid_void", "A cancelled item needs its product, a quantity and a reason."));
            }

            var shelf = catalog.Price([new CartLine(1, new ProductCode(voided.Product), Quantity.Of(voided.Quantity))], edge.Store, now, Currency.BRL);
            var unit = shelf.IsComplete ? shelf.Lines.Single().UnitPrice : UnitPrice.Of(0m, Currency.BRL);
            var line = sale.Value.AddLine(new ProductCode(voided.Product), Quantity.Of(voided.Quantity), unit);
            if (line.IsFailure) return (null, Fail(line.Error));
            var cancelled = sale.Value.CancelLine(line.Value.Number, voided.Reason);
            if (cancelled.IsFailure) return (null, Fail(cancelled.Error));
        }

        foreach (var tender in body.Payments)
        {
            if (!TenderCodes.TryParse(tender.Method, out var method))
            {
                return (null, LocalOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "sales.unknown_method", tender.Method));
            }

            var tef = tender.AcquirerNsu is null || tender.TefTransactionId is null ? null : new TefReference(tender.AcquirerNsu, tender.TefTransactionId, tender.AuthorizationCode);
            var paid = sale.Value.AddPayment(method, new Money(tender.Amount, Currency.BRL), tef);
            if (paid.IsFailure) return (null, Fail(paid.Error));
        }

        var completed = sale.Value.Complete(now);
        if (completed.IsFailure) return (null, Fail(completed.Error));
        var done = sale.Value;
        var evt = done.DomainEvents.OfType<SaleCompleted>().Single();

        foreach (var group in done.Payments.GroupBy(p => p.Method))
        {
            var kept = group.Aggregate(Money.Zero(done.Currency), (a, p) => a + p.Amount);
            if (group.Key == PaymentMethod.Cash) kept -= done.Change;
            if (kept.Amount > 0m) session.RecordPayment(group.Key, kept);
        }

        // A card charge given back meanwhile, or already paying another sale, stops it here -
        // before the NFC-e. The others are marked seen, out of the compensation's reach.
        if (tef is not null)
        {
            try
            {
                await tef.HoldAsync(Captures(done), ct);
            }
            catch (TefCaptureUnavailableException ex)
            {
                return (null, LocalOutcome.Fail(StatusCodes.Status409Conflict, ex.Code, ex.Message));
            }
        }

        // The NFC-e: a document already issued for this sale (the till retried after a crash)
        // is reused, never issued again under a new number.
        var previous = (await fiscalDocuments.OfSaleAsync(done.Id.Value, ct))
            .FirstOrDefault(d => d.Status is RetailFlow.Fiscal.Issuance.FiscalDocumentStatus.Authorized or RetailFlow.Fiscal.Issuance.FiscalDocumentStatus.PendingTransmission);
        IssuedReceipt receipt;
        try
        {
            receipt = previous is not null
                ? new IssuedReceipt(previous, string.Empty, fiscal.ConsultationUrl.ToString())
                : await emitter.IssueAsync(done.Id.Value, Items(evt, catalog, fiscal), Payments(done), done.Change.Amount, body.ConsumerCpf, ct);
        }
        catch (FiscalNumbersExhaustedException ex)
        {
            return (null, LocalOutcome.Fail(StatusCodes.Status503ServiceUnavailable, "fiscal.numbers_exhausted", ex.Message));
        }

        if (receipt.Document.Status == RetailFlow.Fiscal.Issuance.FiscalDocumentStatus.Rejected)
        {
            return (null, LocalOutcome.Fail(StatusCodes.Status422UnprocessableEntity, "fiscal.rejected",
                $"SEFAZ {receipt.Document.LastStatusCode}: {receipt.Document.LastReason}"));
        }

        var receiptResponse = new CheckoutResponse(
            done.Id.Value, done.Key.ToString(), done.Total.Amount, done.Change.Amount, receipt.Document.Key.Value,
            receipt.Document.IsContingency ? "contingency" : "normal", receipt.Document.Protocol, receipt.QrCode, receipt.ConsultationUrl);

        var response = JsonSerializer.Serialize(receiptResponse, Json);
        return (new PreparedSale(done, receiptResponse, response, CloudPayload(body, done, evt, sequence)), null);
    }

    /// <summary>In the transaction that writes the sale: its card captures are taken (ADR-0016).</summary>
    public Task SettleTefAsync(PreparedSale prepared, SqliteTransaction transaction, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        return tef is null ? Task.CompletedTask : tef.SettleAsync(Captures(prepared.Sale), transaction, ct);
    }

    private static List<TefReference> Captures(Sale sale) => [.. sale.Payments.Where(p => p.Tef is not null).Select(p => p.Tef!)];

    private static List<NfceItem> Items(SaleCompleted sale, EdgeCatalog catalog, FiscalSettings fiscal) =>
    [
        .. sale.Lines.Select(l =>
        {
            var product = catalog.Product(l.ProductCode) ?? throw new InvalidOperationException($"Product {l.ProductCode} is not in the replica.");
            var gross = decimal.Round(l.Quantity * l.UnitPrice, 2, MidpointRounding.ToEven);
            var taxes = TaxEngine.ComputeItem(new TaxableItem(l.LineNumber, l.ProductCode, l.Net, product.Tax), fiscal.TaxProfile, IbsCbsRates.TestYear2026);
            return new NfceItem(l.ProductCode, product.Gtin, product.Description, product.Unit, l.Quantity, l.UnitPrice, gross, l.Discount, product.Tax, taxes);
        }),
    ];

    private static List<NfcePayment> Payments(Sale sale) =>
    [
        .. sale.Payments.Select(p => new NfcePayment(p.Method switch
        {
            PaymentMethod.Cash => PaymentCode.Cash,
            PaymentMethod.Credit => PaymentCode.Credit,
            PaymentMethod.Debit => PaymentCode.Debit,
            PaymentMethod.Pix => PaymentCode.Pix,
            PaymentMethod.Voucher => PaymentCode.MealVoucher,
            _ => PaymentCode.StoreCredit,
        }, p.Amount.Amount, p.Tef?.AuthorizationCode)),
    ];

    /// <summary>What the cloud's POST /sales expects, priced as the Edge priced it.</summary>
    private static string CloudPayload(CheckoutRequest body, Sale sale, SaleCompleted evt, long sequence) => JsonSerializer.Serialize(new
    {
        saleId = sale.Id.Value,
        registerId = body.RegisterId,
        sequence,
        lines = sale.Lines.Where(l => !l.Cancelled).Select(l => new
        {
            product = l.Product.Value,
            quantity = l.Quantity.Value,
            unitPrice = l.UnitPrice.Value,
            discount = l.LineDiscount.Amount,
            pricing = l.Pricing is null ? null : new
            {
                unitPriceRuleId = l.Pricing.UnitPriceRuleId,
                promotions = l.Pricing.Promotions.Select(p => new { ruleId = p.RuleId, discount = p.Discount }),
            },
        }),
        payments = sale.Payments.Select(p => new
        {
            method = TenderCodes.Of(p.Method),
            amount = p.Amount.Amount,
            acquirerNsu = p.Tef?.AcquirerNsu,
            tefTransactionId = p.Tef?.ConcentratorTransactionId,
            authorizationCode = p.Tef?.AuthorizationCode,
        }),
        voids = sale.Lines.Where(l => l.Cancelled).Select(l => new
        {
            product = l.Product.Value,
            quantity = l.Quantity.Value,
            unitPrice = l.UnitPrice.Value,
            reason = l.CancellationReason,
        }),
        discount = 0m,
        total = evt.Net,
    }, Json);

    internal static OutboxMessage Message(EdgeOptions edge, Guid aggregate, string type, string payload, TimeProvider time) => new()
    {
        Tenant = edge.Tenant,
        OccurredAt = time.GetUtcNow(),
        AggregateId = aggregate,
        Type = type,
        Payload = payload,
    };

    private static LocalOutcome Fail(RetailFlow.SharedKernel.Results.Error error) => LocalOutcome.Fail(
        error.Type == RetailFlow.SharedKernel.Results.ErrorType.Conflict ? StatusCodes.Status409Conflict : StatusCodes.Status422UnprocessableEntity,
        error.Code,
        error.Message);
}
