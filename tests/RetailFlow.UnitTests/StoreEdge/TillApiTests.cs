using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Coordination.Partitioning;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.Fiscal.Taxation;
using RetailFlow.Payments;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreEdge;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Customers;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.LocalApi;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Sync;
using RetailFlow.StoreEdge.Tef;

namespace RetailFlow.UnitTests.StoreEdge;

/// <summary>
/// What the till app (CRONOGRAMA phase 9) asks the Edge beyond the sale itself: find a
/// product, price the cart as it grows, pick an open session back up - and the two
/// failures it exposed: a price whose product never reached the store, and a delta the
/// Edge cannot apply.
/// </summary>
public sealed class TillApiTests : IAsyncLifetime
{
    private const string Coffee = "7891000100103";
    private const string Milk = "7891000200200";
    private const string Ghost = "SAP-SEM-NCM"; // priced in the ERP, held back by the cloud for lacking NCM

    private static readonly Guid StoreGuid = Guid.CreateVersion7();
    private static readonly Guid DeviceGuid = Guid.CreateVersion7();

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rf-edge-till-{Guid.NewGuid():N}.db");
    private readonly IOptions<EdgeOptions> _options = Options.Create(new EdgeOptions { StoreId = StoreGuid, DeviceId = DeviceGuid });
    private readonly FiscalSettings _fiscal = new() { Csc = "CSC-HOMOLOGACAO" };

    private RetailFlow.StoreEdge.Storage.LocalDatabase _db = null!;
    private EdgeCatalog _catalog = null!;
    private EdgeCashSessions _sessions = null!;
    private CashDesk _desk = null!;
    private Checkout _checkout = null!;
    private NumberRangeStore _numbers = null!;
    private EdgeFiscalDocuments _documents = null!;
    private LocalOutbox _outbox = null!;

    public async Task InitializeAsync()
    {
        _db = EdgeTestDatabase.Create(_file);
        await _db.EnsureCreatedAsync();

        _numbers = new NumberRangeStore(_db, DeviceId.From(DeviceGuid));
        await _numbers.SaveLeaseAsync(NumberRange.Lease(DeviceId.From(DeviceGuid), 65, _fiscal.Series, 1, 1000));

        _catalog = new EdgeCatalog(_db);
        var since = DateTimeOffset.UtcNow.AddYears(-1);
        await _catalog.ApplyAsync(new CatalogDelta("w1",
            [
                new ReplicatedProduct(Coffee, "CAFE TORRADO 500G", Coffee, "UN", new TaxClassification("09012100", null, 0, "5102", IcmsTreatment.Taxed, 18m)),
                new ReplicatedProduct(Milk, "LEITE UHT INTEGRAL 1L", null, "UN", new TaxClassification("04012010", null, 0, "5102", IcmsTreatment.Taxed, 7m)),
                new ReplicatedProduct("BANANA", "BANANA PRATA", null, "KG", new TaxClassification("08039000", null, 0, "5102", IcmsTreatment.Taxed, 0m)),
            ],
            [
                new PriceRuleDocument("list-cafe", "list", null, since, null, Coffee, 18.90m),
                new PriceRuleDocument("list-leite", "list", null, since, null, Milk, 5.00m),
                new PriceRuleDocument("leve3pague2", "buy_x_pay_y", null, since, null, Milk, Buy: 3, Pay: 2, Priority: 1),
                new PriceRuleDocument("list-ghost", "list", null, since, null, Ghost, 99m),
            ],
            []));

        _sessions = new EdgeCashSessions(_db);
        _outbox = new LocalOutbox(_db);
        _documents = new EdgeFiscalDocuments(_db);
        _desk = new CashDesk(_sessions, _outbox, _db, _options, TimeProvider.System);
        var emitter = new NfceEmitter(_fiscal, _numbers, new TestCertificate(), new UnreachableSefaz(), new ContingencyController(), _documents, TimeProvider.System);
        _checkout = new Checkout(new EdgeSales(_db), new EdgeCustomers(_db), _sessions, _catalog, emitter, _documents, _fiscal, _outbox, _db, _options, TimeProvider.System);
    }

    public Task DisposeAsync()
    {
        EdgeTestDatabase.Delete(_db, _file);
        return Task.CompletedTask;
    }

    private static T Value<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

    private List<ProductHit> Find(string q) => Value<List<ProductHit>>(LocalApiEndpoints.FindProducts(q, _catalog, _options, TimeProvider.System));

    [Fact]
    public void AScannedGtin_AnswersWithThatProductAlone()
    {
        var hit = Assert.Single(Find(Coffee));
        Assert.Equal("CAFE TORRADO 500G", hit.Description);
        Assert.Equal(18.90m, hit.UnitPrice);
    }

    [Fact]
    public void Words_FindByName_InAnyOrderAndCase()
    {
        Assert.Equal([Milk], Find("integral leite").Select(h => h.Code));
        Assert.Equal(["BANANA PRATA", "CAFE TORRADO 500G"], Find("a").Select(h => h.Description).Take(2));
        Assert.Empty(Find("picanha"));
    }

    [Fact]
    public void AProductWithoutAValidPrice_IsListed_ButWithoutAPrice()
    {
        // The till must be able to say "no price" instead of "not found".
        var banana = Assert.Single(Find("banana"));
        Assert.Null(banana.UnitPrice);
    }

    [Fact]
    public void TheQuote_PricesTheWholeCart_SoAPromotionAcrossLinesShows()
    {
        var quote = Value<QuoteResponse>(LocalApiEndpoints.Quote(
            new QuoteRequest([new CartLineRequest(Coffee, 1), new CartLineRequest(Milk, 3)]), _catalog, _options, TimeProvider.System));

        var milk = quote.Lines.Single(l => l.Product == Milk);
        Assert.Equal(15.00m, milk.Gross);
        Assert.Equal(5.00m, milk.Discount); // leve 3 pague 2
        Assert.Contains("leve3pague2", milk.Promotions);
        Assert.Equal(18.90m + 10.00m, quote.Total);
        Assert.Empty(quote.Unpriced);
    }

    [Fact]
    public void TheQuote_NamesWhatCannotBeSold()
    {
        var quote = Value<QuoteResponse>(LocalApiEndpoints.Quote(
            new QuoteRequest([new CartLineRequest("BANANA", 1.25m), new CartLineRequest(Ghost, 1)]), _catalog, _options, TimeProvider.System));

        Assert.Equal(["BANANA", Ghost], quote.Unpriced.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AMalformedCart_IsRefused()
    {
        var result = LocalApiEndpoints.Quote(new QuoteRequest([new CartLineRequest(Coffee, 0)]), _catalog, _options, TimeProvider.System);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ProblemHttpResult>(result).StatusCode);
    }

    [Fact]
    public async Task APriceWhoseProductNeverReachedTheStore_IsRefusedAt422_NotAServerError()
    {
        await _desk.OpenAsync(new OpenSessionRequest(Guid.CreateVersion7(), "CX01", Guid.CreateVersion7(), DateOnly.FromDateTime(DateTime.Today), 100m));

        var sold = await _checkout.RunAsync(new CheckoutRequest(Guid.CreateVersion7(), "CX01",
            [new CartLineRequest(Ghost, 1)], [new TenderRequest("cash", 100m)]));

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, sold.Status);
        Assert.Equal("sales.not_in_replica", sold.Title);
        Assert.Contains(Ghost, sold.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARegistersOpenSession_CanBePickedUpAgain_UntilItCloses()
    {
        var sessionId = Guid.CreateVersion7();
        var operatorId = Guid.CreateVersion7();
        await _desk.OpenAsync(new OpenSessionRequest(sessionId, "CX07", operatorId, DateOnly.FromDateTime(DateTime.Today), 50m));

        var found = Value<CashSessionOpenResponse>(await LocalApiEndpoints.ActiveSessionAsync("CX07", _sessions, CancellationToken.None));
        Assert.Equal(sessionId, found.SessionId);
        Assert.Equal(operatorId, found.OperatorId); // the till resumes it only for this operator
        Assert.Equal("open", found.Status);

        Assert.IsType<NotFound>(await LocalApiEndpoints.ActiveSessionAsync("CX08", _sessions, CancellationToken.None));
    }

    [Fact]
    public async Task ADeltaTheEdgeCannotApply_FailsThatStepOnly_AndTheEdgeKeepsRunning()
    {
        // A rule kind this build does not know used to escape the sync worker and stop the
        // host - and every till with it - over data the store can sell without.
        const string delta = """
            {"watermark":"w2","products":[],"priceRules":[{"id":"x","kind":"tiered","store":null,"validFrom":"2026-01-01T00:00:00Z","product":"7891000100103","price":1}],"removedPriceRules":[]}
            """;
        using var sync = new CloudSyncWorker(_outbox, _catalog, _numbers, _documents, _fiscal, new CatalogOnlyCloud(delta), _options, TimeProvider.System,
            NullLogger<CloudSyncWorker>.Instance);

        await sync.RunOnceAsync(); // does not throw

        Assert.Equal("w1", await _catalog.WatermarkAsync()); // nothing half-applied; retried next cycle
        Assert.Equal(18.90m, Assert.Single(Find(Coffee)).UnitPrice);
    }

    [Fact]
    public async Task TheSimulatedConcentrator_Approves_ExceptAmountsEndingIn99()
    {
        var concentrator = new SimulatedConcentrator(TimeProvider.System);

        var approved = await concentrator.AuthorizeAsync(new TefRequest(IdempotencyKey.From(Guid.NewGuid()), new Money(18.22m, Currency.BRL), "debit"));
        Assert.StartsWith("SIM", approved.AcquirerNsu, StringComparison.Ordinal);
        Assert.NotNull(approved.AuthorizationCode);

        await Assert.ThrowsAsync<TefDeclinedException>(() =>
            concentrator.AuthorizeAsync(new TefRequest(IdempotencyKey.From(Guid.NewGuid()), new Money(10.99m, Currency.BRL), "credit")));
    }

    /// <summary>
    /// ADR-0030, "processo morto no meio da transação" (ADR-0016 at the store): the card was
    /// charged and the NFC-e issued - the point of no return - and the process died before
    /// the sale was written. Death is the write transaction never committing. The till
    /// resumes by sending the same sale and the same TEF key again: the customer is charged
    /// once, the NFC-e keeps its number, and the sale and its message exist once.
    /// </summary>
    [Fact]
    public async Task ASaleWhoseProcessDiedAfterTheNfce_IsResumedByTheRetry_ChargedAndNumberedOnce()
    {
        await _desk.OpenAsync(new OpenSessionRequest(Guid.CreateVersion7(), "CX09", Guid.CreateVersion7(), DateOnly.FromDateTime(DateTime.Today), 50m));
        var concentrator = new CountingConcentrator();
        var key = IdempotencyKey.From(Guid.CreateVersion7());
        var charged = await new TefAdapter(concentrator, _db, TimeProvider.System).AuthorizeAsync(new TefRequest(key, new Money(18.90m, Currency.BRL), "credit"));
        var sale = new CheckoutRequest(Guid.CreateVersion7(), "CX09", [new CartLineRequest(Coffee, 1)],
            [new TenderRequest("credit", 18.90m, charged.AcquirerNsu, charged.ConcentratorTransactionId, charged.AuthorizationCode)]);

        await ExecAsync("CREATE TRIGGER die BEFORE INSERT ON outbox_messages BEGIN SELECT RAISE(ABORT, 'process died'); END");
        await Assert.ThrowsAnyAsync<Microsoft.Data.Sqlite.SqliteException>(() => _checkout.RunAsync(sale));
        // SEFAZ is down here, so the NFC-e went to contingency: the normal attempt superseded, the contingency one live.
        var issued = await CountAsync($"SELECT count(*) FROM fiscal_documents WHERE sale_id = '{sale.SaleId}'");
        var live = await ScalarAsync($"SELECT access_key FROM fiscal_documents WHERE sale_id = '{sale.SaleId}' AND status = 'PendingTransmission'");
        Assert.Equal(0, await CountAsync($"SELECT count(*) FROM sales_sales WHERE id = '{sale.SaleId}'")); // nothing half-written
        await ExecAsync("DROP TRIGGER die");

        // The restarted till: same TEF key, same sale.
        var again = await new TefAdapter(concentrator, _db, TimeProvider.System).AuthorizeAsync(new TefRequest(key, new Money(18.90m, Currency.BRL), "credit"));
        var resumed = await _checkout.RunAsync(sale);

        Assert.Equal(StatusCodes.Status201Created, resumed.Status);
        Assert.Equal((charged.AcquirerNsu, 1), (again.AcquirerNsu, concentrator.Calls));
        Assert.Equal(issued, await CountAsync($"SELECT count(*) FROM fiscal_documents WHERE sale_id = '{sale.SaleId}'")); // no new number
        using (var receipt = System.Text.Json.JsonDocument.Parse(resumed.Json!))
        {
            Assert.Equal(live, receipt.RootElement.GetProperty("accessKey").GetString()); // the customer's NFC-e is the one issued before the crash
        }

        Assert.Equal(1, await CountAsync($"SELECT count(*) FROM sales_sales WHERE id = '{sale.SaleId}'"));
        Assert.Equal(1, await CountAsync($"SELECT count(*) FROM outbox_messages WHERE aggregate_id = '{sale.SaleId}'"));
    }

    [Fact]
    public async Task ANewSale_IsRefusedUpFront_WhenTheDiskIsFull_ButARecordedOneStillAnswers()
    {
        await _desk.OpenAsync(new OpenSessionRequest(Guid.CreateVersion7(), "CX10", Guid.CreateVersion7(), DateOnly.FromDateTime(DateTime.Today), 50m));
        var recorded = new CheckoutRequest(Guid.CreateVersion7(), "CX10", [new CartLineRequest(Coffee, 1)], [new TenderRequest("cash", 20m)]);
        Assert.Equal(StatusCodes.Status201Created, (await _checkout.RunAsync(recorded)).Status);
        var emitter = new NfceEmitter(_fiscal, _numbers, new TestCertificate(), new UnreachableSefaz(), new ContingencyController(), _documents, TimeProvider.System);
        var full = new Checkout(new EdgeSales(_db), new EdgeCustomers(_db), _sessions, _catalog, emitter, _documents, _fiscal, _outbox, _db, _options, TimeProvider.System,
            new RetailFlow.StoreEdge.Storage.DiskSpace(new NoRoom(), new RetailFlow.StoreEdge.Storage.DiskSettings()));
        var documents = await CountAsync("SELECT count(*) FROM fiscal_documents");

        var refused = await full.RunAsync(recorded with { SaleId = Guid.CreateVersion7() });

        Assert.Equal((507, "storage.full"), (refused.Status, refused.Title));
        Assert.Equal(documents, await CountAsync("SELECT count(*) FROM fiscal_documents")); // no NFC-e number taken
        Assert.Equal(StatusCodes.Status200OK, (await full.RunAsync(recorded)).Status);        // the till's retry of a recorded sale
    }

    [Fact]
    public async Task AnItemTakenOffTheCart_TravelsToTheCloud_WithItsReason_AndChargesNothing()
    {
        await _desk.OpenAsync(new OpenSessionRequest(Guid.CreateVersion7(), "CX11", Guid.CreateVersion7(), DateOnly.FromDateTime(DateTime.Today), 50m));
        var sale = new CheckoutRequest(Guid.CreateVersion7(), "CX11", [new CartLineRequest(Coffee, 1)], [new TenderRequest("cash", 20m)],
            Voids: [new VoidedLineRequest(Milk, 2, "Registro errado")]);

        var sold = await _checkout.RunAsync(sale);

        Assert.Equal(StatusCodes.Status201Created, sold.Status);
        using var receipt = System.Text.Json.JsonDocument.Parse(sold.Json!);
        Assert.Equal(18.90m, receipt.RootElement.GetProperty("total").GetDecimal());
        var payload = await ScalarAsync($"SELECT payload FROM outbox_messages WHERE aggregate_id = '{sale.SaleId}'");
        using var cloud = System.Text.Json.JsonDocument.Parse(payload!);
        var voided = Assert.Single(cloud.RootElement.GetProperty("voids").EnumerateArray());
        Assert.Equal((Milk, 2m, 5.00m, "Registro errado"), (voided.GetProperty("product").GetString(), voided.GetProperty("quantity").GetDecimal(),
            voided.GetProperty("unitPrice").GetDecimal(), voided.GetProperty("reason").GetString()));
        Assert.Single(cloud.RootElement.GetProperty("lines").EnumerateArray());
    }

    /// <summary>Fase 9: the receipt reprinted on the store's printer says what the signed NFC-e says.</summary>
    [Fact]
    public async Task TheReceipt_IsPrintedFromTheSignedNfce_WithTheQrCode_AndTheDrawerOnlyWhenAsked()
    {
        await _desk.OpenAsync(new OpenSessionRequest(Guid.CreateVersion7(), "CX12", Guid.CreateVersion7(), DateOnly.FromDateTime(DateTime.Today), 50m));
        var sale = new CheckoutRequest(Guid.CreateVersion7(), "CX12", [new CartLineRequest(Coffee, 2)], [new TenderRequest("cash", 50m)], ConsumerCpf: "52998224725");
        Assert.Equal(StatusCodes.Status201Created, (await _checkout.RunAsync(sale)).Status);
        var printer = new CapturingPrinter();
        var desk = new RetailFlow.StoreEdge.Peripherals.ReceiptDesk(new EdgeSales(_db), _documents, printer);

        var receipt = (await desk.ReceiptAsync(sale.SaleId))!;
        Assert.IsType<NoContent>(await desk.PrintAsync(sale.SaleId, openDrawer: true, CancellationToken.None));
        Assert.IsType<NoContent>(await desk.PrintAsync(sale.SaleId, openDrawer: false, CancellationToken.None));

        Assert.Equal(("CAFE TORRADO 500G", 2m, 37.80m, "52998224725", true), (receipt.Lines.Single().Description, receipt.Lines.Single().Quantity, receipt.Total, receipt.ConsumerCpf, receipt.Contingency));
        Assert.Equal([("Dinheiro", 50m)], receipt.Payments);
        Assert.Equal(12.20m, receipt.Change);
        Assert.Equal(RetailFlow.StoreEdge.Peripherals.EscPosDanfe.OpenDrawer, printer.Jobs[0][..5]);
        Assert.NotEqual(RetailFlow.StoreEdge.Peripherals.EscPosDanfe.OpenDrawer, printer.Jobs[1][..5]);
        Assert.Contains(receipt.QrCode, Encoding.Latin1.GetString(printer.Jobs[1]), StringComparison.Ordinal);

        var qr = Assert.IsType<ContentHttpResult>(await desk.QrCodeAsync(sale.SaleId, CancellationToken.None));
        Assert.Equal("image/svg+xml", qr.ContentType);
        Assert.StartsWith("<svg", qr.ResponseContent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutAPrinter_TheTillIsToldToPrintFromTheBrowser()
    {
        var desk = new RetailFlow.StoreEdge.Peripherals.ReceiptDesk(new EdgeSales(_db), _documents);

        var result = Assert.IsType<ProblemHttpResult>(await desk.PrintAsync(Guid.CreateVersion7(), openDrawer: false, CancellationToken.None));

        Assert.Equal(("printer.not_configured", StatusCodes.Status409Conflict), (result.ProblemDetails.Title, result.StatusCode));
    }

    private sealed class CapturingPrinter : RetailFlow.StoreEdge.Peripherals.IReceiptPrinter
    {
        public List<byte[]> Jobs { get; } = [];

        public Task PrintAsync(ReadOnlyMemory<byte> escPos, CancellationToken cancellationToken = default)
        {
            Jobs.Add(escPos.ToArray());
            return Task.CompletedTask;
        }
    }

    private sealed class NoRoom : RetailFlow.StoreEdge.Storage.IFreeSpace
    {
        public long? FreeBytes() => 10_000_000;
    }

    private sealed class CountingConcentrator : ITefConcentrator
    {
        public int Calls { get; private set; }

        public Task<TefReference> AuthorizeAsync(TefRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new TefReference("NSU" + Calls, "TX" + Calls, "AUTH" + Calls));
        }
    }

    private async Task ExecAsync(string sql)
    {
        await using var connection = await _db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string?> ScalarAsync(string sql)
    {
        await using var connection = await _db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync() as string;
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = await _db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>SEFAZ out of reach: the NFC-e goes to contingency, which these tests do not look at.</summary>
    private sealed class UnreachableSefaz : ISefazClient
    {
        public Task<SefazAnswer> AuthorizeAsync(string signedNfeXml, long batchId, CancellationToken cancellationToken = default) => Task.FromResult(SefazAnswer.Unreachable("down"));

        public Task<SefazAnswer> ConsultAsync(AccessKey key, CancellationToken cancellationToken = default) => Task.FromResult(SefazAnswer.Unreachable("down"));

        public Task<SefazAnswer> StatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(SefazAnswer.Unreachable("down"));

        public Task<SefazAnswer> SendEventAsync(string signedEventXml, long batchId, CancellationToken cancellationToken = default) => Task.FromResult(SefazAnswer.Unreachable("down"));

        public Task<SefazAnswer> InutilizeAsync(string signedInutilizationXml, CancellationToken cancellationToken = default) => Task.FromResult(SefazAnswer.Unreachable("down"));
    }

    /// <summary>A cloud that answers only the catalog feed; every other call finds the link down.</summary>
    private sealed class CatalogOnlyCloud(string catalogJson) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(catalogJson)) { BaseAddress = new Uri("http://gateway.test/") };

        private sealed class Handler(string catalogJson) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                request.RequestUri!.AbsolutePath.EndsWith(CloudSyncWorker.CatalogPath, StringComparison.Ordinal)
                    ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(catalogJson, Encoding.UTF8, "application/json") })
                    : throw new HttpRequestException("link down");
        }
    }
}
