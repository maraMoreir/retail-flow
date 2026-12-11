using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Coordination.Partitioning;
using RetailFlow.Fiscal.Issuance;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.Fiscal.Taxation;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreEdge;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.LocalApi;
using RetailFlow.StoreEdge.Customers;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Returns;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Sync;
using RetailFlow.StoreEdge.Tef;

namespace RetailFlow.UnitTests.StoreEdge;

/// <summary>
/// Fase 4's "done when": with the network really down, the store sells, issues in
/// contingency and reconciles when it comes back. Everything here is the real Edge - the
/// encrypted SQLite, the replica, the checkout, the NFC-e signed with an A1, the outbox,
/// the workers - except the far ends of the wire, SEFAZ and the cloud, which can be
/// switched off.
/// </summary>
public sealed class StoreOfflineAcceptanceTests : IAsyncLifetime, IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly Guid StoreGuid = Guid.CreateVersion7();
    private static readonly Guid DeviceGuid = Guid.CreateVersion7();

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rf-edge-acc-{Guid.NewGuid():N}.db");
    private readonly SwitchableSefaz _sefaz = new();
    private readonly SwitchableCloud _cloud = new();
    private readonly FiscalSettings _fiscal = new() { Csc = "CSC-HOMOLOGACAO" };
    private readonly IOptions<EdgeOptions> _options = Options.Create(new EdgeOptions { StoreId = StoreGuid, DeviceId = DeviceGuid, TefFloorLimit = 50m });

    private RetailFlow.StoreEdge.Storage.LocalDatabase _db = null!;
    private LocalOutbox _outbox = null!;
    private EdgeCatalog _catalog = null!;
    private EdgeFiscalDocuments _documents = null!;
    private ContingencyController _contingency = null!;
    private CashDesk _desk = null!;
    private Checkout _checkout = null!;
    private ReturnDesk _returns = null!;
    private ExchangeDesk _exchanges = null!;
    private CashDrawer _drawer = null!;
    private CustomerDesk _customers = null!;
    private CloudSyncWorker _sync = null!;
    private FiscalTransmissionWorker _fiscalWorker = null!;
    private TefAdapter _tef = null!;

    public async Task InitializeAsync()
    {
        _db = EdgeTestDatabase.Create(_file);
        await _db.EnsureCreatedAsync();

        var numbers = new NumberRangeStore(_db, DeviceId.From(DeviceGuid));
        await numbers.SaveLeaseAsync(NumberRange.Lease(DeviceId.From(DeviceGuid), 65, _fiscal.Series, 1, 1000));

        _outbox = new LocalOutbox(_db);
        _catalog = new EdgeCatalog(_db);
        await _catalog.ApplyAsync(new CatalogDelta("w1",
            [
                new ReplicatedProduct("7891000100103", "CAFE 500G", "7891000100103", "UN", new TaxClassification("09012100", null, 0, "5102", IcmsTreatment.Taxed, 18m)),
                new ReplicatedProduct("7891000200200", "LEITE 1L", null, "UN", new TaxClassification("04012010", null, 0, "5102", IcmsTreatment.Taxed, 7m, PisCofins: PisCofinsTreatment.ZeroRate)),
            ],
            [
                new PriceRuleDocument("list-cafe", "list", null, DateTimeOffset.UtcNow.AddYears(-1), null, "7891000100103", 12.90m),
                new PriceRuleDocument("list-leite", "list", null, DateTimeOffset.UtcNow.AddYears(-1), null, "7891000200200", 5.49m),
                new PriceRuleDocument("leve3pague2", "buy_x_pay_y", null, DateTimeOffset.UtcNow.AddYears(-1), null, "7891000200200", Buy: 3, Pay: 2, Priority: 1),
            ],
            []));

        var sessions = new EdgeCashSessions(_db);
        var sales = new EdgeSales(_db);
        _documents = new EdgeFiscalDocuments(_db);
        _contingency = new ContingencyController();
        var certificate = new TestCertificate();
        var emitter = new NfceEmitter(_fiscal, numbers, certificate, _sefaz, _contingency, _documents, TimeProvider.System);

        _desk = new CashDesk(sessions, _outbox, _db, _options, TimeProvider.System);
        var customers = new EdgeCustomers(_db);
        _customers = new CustomerDesk(new CloudCustomerLookup(_cloud), customers, _options, TimeProvider.System);
        _checkout = new Checkout(sales, customers, sessions, _catalog, emitter, _documents, _fiscal, _outbox, _db, _options, TimeProvider.System);
        var returns = new EdgeReturns(_db);
        var locks = new ReturnLocks();
        _returns = new ReturnDesk(sales, sessions, returns, locks, _outbox, _db, RetailFlow.Returns.ReturnSettings.Default, _options, TimeProvider.System);
        _exchanges = new ExchangeDesk(_returns, _checkout, sales, sessions, returns, locks, _outbox, _db, _options, TimeProvider.System);
        _drawer = new CashDrawer(sessions, _outbox, _db, _options, TimeProvider.System);
        _sync = new CloudSyncWorker(_outbox, _catalog, numbers, _documents, _fiscal, _cloud, _options, TimeProvider.System, NullLogger<CloudSyncWorker>.Instance);
        _fiscalWorker = new FiscalTransmissionWorker(_sefaz, _contingency, _documents, certificate, _fiscal, _options, TimeProvider.System,
            NullLogger<FiscalTransmissionWorker>.Instance);
        _tef = new TefAdapter(new UnconfiguredConcentrator(), _db, TimeProvider.System, new TefOptions(50m));
    }

    public void Dispose()
    {
        _sync?.Dispose();
        _fiscalWorker?.Dispose();
    }

    public Task DisposeAsync()
    {
        EdgeTestDatabase.Delete(_db, _file);
        return Task.CompletedTask;
    }

    private async Task<string> OpenRegisterAsync(string register = "003")
    {
        var opened = await _desk.OpenAsync(new OpenSessionRequest(Guid.CreateVersion7(), register, Guid.CreateVersion7(), DateOnly.FromDateTime(DateTime.Today), 100m));
        Assert.Equal(201, opened.Status);
        return register;
    }

    private static CheckoutRequest Cart(Guid saleId, string register) => new(saleId, register,
        [new CartLineRequest("7891000100103", 1), new CartLineRequest("7891000200200", 3)],
        [new TenderRequest("cash", 50m)]);

    private static CheckoutResponse Read(LocalOutcome outcome) =>
        JsonSerializer.Deserialize<CheckoutResponse>(outcome.Json!, Web)!;

    [Fact]
    public async Task TheCloudDown_IsNotSefazDown_TheNfceIsIssuedNormally()
    {
        // ADR-0030's "most likely confusion": a store without the cloud is not a store
        // without SEFAZ. Going to contingency here would start a transmission deadline and
        // a fiscal risk for nothing.
        _cloud.Down = true;
        var register = await OpenRegisterAsync();

        var sold = Read(await _checkout.RunAsync(Cart(Guid.CreateVersion7(), register)));
        await _sync.RunOnceAsync();

        Assert.Equal("normal", sold.Emission);
        Assert.NotNull(sold.Protocol);
        Assert.Equal(2, (await _outbox.PendingAsync(10)).Count); // the cloud gets it later
    }

    [Fact]
    public async Task SefazDown_IsNotTheCloudDown_TheSaleReachesTheCloudAtOnce()
    {
        _sefaz.Down = true;
        var register = await OpenRegisterAsync();

        var sold = Read(await _checkout.RunAsync(Cart(Guid.CreateVersion7(), register)));
        await _sync.RunOnceAsync();

        Assert.Equal("contingency", sold.Emission);
        Assert.Empty(await _outbox.PendingAsync(10)); // contingency is fiscal, not connectivity
        Assert.Equal([LocalApiEndpoints.SessionOpenedType, LocalApiEndpoints.SaleCompletedType], _cloud.Received.Select(m => m.Type));
    }

    [Fact]
    public async Task AnIdentifiedSale_StartedOnline_FinishesOffline_AndTheCardLeavesWithIt()
    {
        const string cpf = "52998224725";
        _cloud.Customers[cpf] = new CloudCustomer(Guid.CreateVersion7(), "1000042", "ANA PEREIRA");
        var register = await OpenRegisterAsync();

        // Identified with the cloud up: the card is cached for this sale.
        var online = await _customers.LookupAsync(new CustomerLookupRequest("529.982.247-25"));
        Assert.Equal(200, online.Status);
        Assert.Contains("\"source\":\"cloud\"", online.Json, StringComparison.Ordinal);
        Assert.All(_cloud.LookupUrls, url => Assert.DoesNotContain(cpf, url, StringComparison.Ordinal)); // the CPF travelled in the body

        // The link drops mid-sale: the till asks again and the cache answers.
        _cloud.Down = true;
        var offline = await _customers.LookupAsync(new CustomerLookupRequest(cpf));
        Assert.Equal(200, offline.Status);
        Assert.Contains("ANA PEREIRA", offline.Json, StringComparison.Ordinal);
        Assert.Contains("\"source\":\"cache\"", offline.Json, StringComparison.Ordinal);

        // The sale closes with the CPF on the NFC-e - and the card is gone with it.
        var sold = await _checkout.RunAsync(Cart(Guid.CreateVersion7(), register) with { ConsumerCpf = cpf });
        Assert.Equal(201, sold.Status);
        var after = await _customers.LookupAsync(new CustomerLookupRequest(cpf));
        Assert.Equal(503, after.Status);
        Assert.Equal("customers.offline", after.Title);
    }

    [Fact]
    public async Task ACustomerTheCloudNoLongerKnows_IsDroppedFromTheStore()
    {
        const string cpf = "52998224725";
        _cloud.Customers[cpf] = new CloudCustomer(Guid.CreateVersion7(), "1000042", "ANA PEREIRA");
        Assert.Equal(200, (await _customers.LookupAsync(new CustomerLookupRequest(cpf))).Status);

        _cloud.Customers.Remove(cpf); // erased in the cloud
        Assert.Equal(404, (await _customers.LookupAsync(new CustomerLookupRequest(cpf))).Status);

        _cloud.Down = true;
        Assert.Equal(503, (await _customers.LookupAsync(new CustomerLookupRequest(cpf))).Status); // not served from a stale cache
        Assert.Equal(400, (await _customers.LookupAsync(new CustomerLookupRequest("52998224700"))).Status);
    }

    [Fact]
    public async Task WithTheNetworkDown_TheStoreSells_IssuesInContingency_AndReconcilesWhenItComesBack()
    {
        _sefaz.Down = true;
        _cloud.Down = true;
        var register = await OpenRegisterAsync();

        // 1. Selling with nothing reachable.
        var saleId = Guid.CreateVersion7();
        var sold = await _checkout.RunAsync(Cart(saleId, register));

        Assert.Equal(201, sold.Status);
        var receipt = Read(sold);
        Assert.Equal("contingency", receipt.Emission);
        Assert.Equal(EmissionMode.OfflineContingency, AccessKey.Parse(receipt.AccessKey).Mode);
        Assert.Equal(23.88m, receipt.Total);  // 12.90 + 3 x 5.49 with one free
        Assert.Equal(26.12m, receipt.Change);
        Assert.Contains("?p=" + receipt.AccessKey + "|2|2|", receipt.QrCode, StringComparison.Ordinal);

        // The cloud is down too: the outbox keeps the session and the sale.
        await _sync.RunOnceAsync();
        Assert.Equal(2, (await _outbox.PendingAsync(10)).Count);

        // 2. SEFAZ comes back: the contingency copy is transmitted, the original that timed
        // out is found not to exist and its number is inutilized - no gap, no duplicate.
        _sefaz.Down = false;
        await _fiscalWorker.RunOnceAsync();

        var documents = await _documents.OfSaleAsync(saleId);
        Assert.Contains(documents, d => d.IsContingency && d.Status == FiscalDocumentStatus.Authorized);
        Assert.Contains(documents, d => !d.IsContingency && d.Status == FiscalDocumentStatus.Inutilized);
        Assert.Empty(await _documents.UnsettledAsync());

        // 3. The cloud comes back: everything the store did reaches it, in order.
        _cloud.Down = false;
        await _sync.RunOnceAsync();

        Assert.Empty(await _outbox.PendingAsync(10));
        Assert.Equal([LocalApiEndpoints.SessionOpenedType, LocalApiEndpoints.SaleCompletedType], _cloud.Received.Select(m => m.Type));

        // 4. Only the authorised copy goes to the archive - the inutilized number does not -
        // and it goes once: the next cycle finds nothing left to send.
        var authorized = Assert.Single(documents, d => d.Status == FiscalDocumentStatus.Authorized);
        Assert.Equal([(authorized.Key.Value, saleId, StoreGuid)], _cloud.Archived.Select(a => (a.AccessKey, a.SaleId, a.StoreId)));
        await _sync.RunOnceAsync();
        Assert.Single(_cloud.Archived);
        Assert.Empty(await _documents.UnarchivedAsync(10));
    }

    [Fact]
    public async Task ADocumentTheArchiveRefuses_StaysOnTheStore_AndIsSentAgain()
    {
        _sefaz.Down = false;
        var register = await OpenRegisterAsync("008");
        await _checkout.RunAsync(Cart(Guid.CreateVersion7(), register));

        _cloud.ArchiveStatus = HttpStatusCode.Conflict;
        Assert.Equal(0, await _sync.ArchiveOnceAsync());
        Assert.Single(await _documents.UnarchivedAsync(10));

        _cloud.ArchiveStatus = HttpStatusCode.OK;
        Assert.Equal(1, await _sync.ArchiveOnceAsync());
        Assert.Empty(await _documents.UnarchivedAsync(10));
    }

    [Fact]
    public async Task ASaleInContingency_IsVisibleInTheBusinessMetrics()
    {
        _sefaz.Down = true;
        var register = await OpenRegisterAsync();
        var closes = new List<(double Seconds, string? Emission)>();
        var documents = new List<(string? Emission, string? Outcome)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == RetailFlow.Telemetry.BusinessMetrics.MeterName) l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (instrument.Name == "retailflow.sale.close.duration") lock (closes) closes.Add((value, Tag(tags, "fiscal.emission")));
        });
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            if (instrument.Name == "retailflow.fiscal.documents") lock (documents) documents.Add((Tag(tags, "fiscal.emission"), Tag(tags, "fiscal.outcome")));
        });
        listener.Start();

        var sold = await _checkout.RunAsync(Cart(Guid.CreateVersion7(), register));

        Assert.Equal(201, sold.Status);
        lock (closes) Assert.Contains(closes, c => c.Emission == "contingency" && c.Seconds > 0);
        lock (documents) Assert.Contains(documents, d => d is ("contingency", nameof(FiscalDocumentStatus.PendingTransmission)));

        static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
        {
            foreach (var tag in tags) if (tag.Key == key) return tag.Value as string;
            return null;
        }
    }

    [Fact]
    public async Task TheTillRetryingTheSameSale_GetsTheSameReceipt_AndNoSecondNumber()
    {
        _sefaz.Down = false;
        var register = await OpenRegisterAsync("004");
        var saleId = Guid.CreateVersion7();

        var first = await _checkout.RunAsync(Cart(saleId, register));
        var again = await _checkout.RunAsync(Cart(saleId, register));

        Assert.Equal((201, 200), (first.Status, again.Status));
        Assert.Equal(first.Json, again.Json);
        Assert.Equal("normal", Read(first).Emission);
        Assert.Single(await _documents.OfSaleAsync(saleId));
        Assert.Equal(1, _sefaz.Authorizations);
    }

    [Fact]
    public async Task AProductWithoutAPriceInTheReplica_IsNotSold()
    {
        var register = await OpenRegisterAsync("005");

        var outcome = await _checkout.RunAsync(new CheckoutRequest(Guid.CreateVersion7(), register,
            [new CartLineRequest("0000000000000", 1)], [new TenderRequest("cash", 10m)]));

        Assert.Equal((422, "sales.unpriced"), (outcome.Status, outcome.Title));
    }

    [Fact]
    public async Task WithoutAnOpenSession_ThereIsNoSale()
    {
        var outcome = await _checkout.RunAsync(Cart(Guid.CreateVersion7(), "999"));

        Assert.Equal((409, "sales.no_open_session"), (outcome.Status, outcome.Title));
    }

    [Fact]
    public async Task OfflineCards_AreAcceptedUpToTheFloorLimit_AndRefusedAboveIt()
    {
        var below = await _tef.AuthorizeAsync(new TefRequest(IdempotencyKey.New(), new Money(49.90m, Currency.BRL), "debit"));
        Assert.StartsWith("OFFLINE-", below.AcquirerNsu, StringComparison.Ordinal);

        await Assert.ThrowsAsync<TefDeclinedException>(() =>
            _tef.AuthorizeAsync(new TefRequest(IdempotencyKey.New(), new Money(50.01m, Currency.BRL), "debit")));
    }

    [Fact]
    public async Task TheDatabase_IsUnreadableWithoutItsKey()
    {
        await OpenRegisterAsync("006");

        var header = new byte[16];
        await using (var stream = new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            await stream.ReadExactlyAsync(header);
        }

        Assert.NotEqual("SQLite format 3\0", System.Text.Encoding.ASCII.GetString(header)); // encrypted at rest
        var stolen = EdgeTestDatabase.Create(_file, "wrong-key");
        await Assert.ThrowsAsync<SqliteException>(async () =>
        {
            await using var connection = await stolen.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM cash_sessions";
            await command.ExecuteScalarAsync();
        });
    }

    [Fact]
    public async Task TheBlindCount_SurvivesARestart()
    {
        var register = await OpenRegisterAsync("007");
        await _checkout.RunAsync(Cart(Guid.CreateVersion7(), register));

        var reloaded = await new EdgeCashSessions(EdgeTestDatabase.Create(_file)).GetActiveAsync(RegisterId.From(register));
        reloaded!.Session.BeginClosing();
        var counts = reloaded.Session.Declare(new Dictionary<RetailFlow.SharedKernel.Payments.PaymentMethod, decimal> { [RetailFlow.SharedKernel.Payments.PaymentMethod.Cash] = 123.88m }, DateTimeOffset.UtcNow).Value;

        Assert.Equal(123.88m, counts.Single().Expected); // 100 float + 23.88 kept
    }

    private static readonly RetailFlow.Returns.Counterparty Consumer = new(
        "12345678909", "MARIA DA SILVA", "Rua B", "20", "Vila Nova", 3550308, "Sao Paulo", "SP", "02002000");

    /// <summary>Line 1 of <see cref="Cart"/>: the coffee, 12.90.</summary>
    private static ReturnRequest CoffeeBack(Guid returnId, Guid saleId, string register, RetailFlow.Returns.Counterparty? consumer = null) => new(
        returnId, saleId, register, [new ReturnItemRequest(1, 1m, "regret")], Consumer: consumer ?? Consumer);

    private static async Task<decimal> ExpectedAsync(RetailFlow.StoreEdge.Storage.LocalDatabase db, string register, RetailFlow.SharedKernel.Payments.PaymentMethod method)
    {
        var loaded = await new EdgeCashSessions(db).GetActiveAsync(RegisterId.From(register));
        loaded!.Session.BeginClosing();
        return loaded.Session.Declare(Enum.GetValues<RetailFlow.SharedKernel.Payments.PaymentMethod>().ToDictionary(m => m, _ => 0m), DateTimeOffset.UtcNow).Value
            .Single(c => c.Method == method).Expected;
    }

    [Fact]
    public async Task WithTheNetworkDown_ACustomerReturnsAnItem_AndTheCloudGetsItAfterTheSale()
    {
        _sefaz.Down = true;
        _cloud.Down = true;
        var register = await OpenRegisterAsync("010");
        var saleId = Guid.CreateVersion7();
        await _checkout.RunAsync(Cart(saleId, register));
        var returnId = Guid.CreateVersion7();

        // At the counter, with nothing reachable: the coffee comes back, the cash leaves the drawer.
        var returned = await _returns.RunAsync(CoffeeBack(returnId, saleId, register));
        var replay = await _returns.RunAsync(CoffeeBack(returnId, saleId, register));

        Assert.Equal((201, 200), (returned.Status, replay.Status));
        Assert.Equal(returned.Json, replay.Json);
        var answer = JsonSerializer.Deserialize<ReturnResponse>(returned.Json!, Web)!;
        Assert.Equal(12.90m, answer.Total);
        Assert.Equal([new ReturnRefundResponse("cash", 12.90m, "refunded")], answer.Refunds);

        // Still offline, the same coffee cannot come back twice: the store's own history says so.
        var again = await _returns.RunAsync(CoffeeBack(Guid.CreateVersion7(), saleId, register));
        Assert.Equal((409, "returns.more_than_sold"), (again.Status, again.Title));

        // 100 float + 23.88 kept - 12.90 handed back.
        Assert.Equal(110.98m, await ExpectedAsync(_db, register, RetailFlow.SharedKernel.Payments.PaymentMethod.Cash));

        // The link comes back: the return reaches the cloud after its sale, with the counter's time.
        _cloud.Down = false;
        await _sync.RunOnceAsync();

        Assert.Equal(
            [LocalApiEndpoints.SessionOpenedType, LocalApiEndpoints.SaleCompletedType, LocalApiEndpoints.ReturnCompletedType],
            _cloud.Received.Select(m => m.Type));
        using var payload = JsonDocument.Parse(_cloud.Payloads[LocalApiEndpoints.ReturnCompletedType]);
        Assert.Equal(returnId, payload.RootElement.GetProperty("returnId").GetGuid());
        Assert.Equal("12345678909", payload.RootElement.GetProperty("consumer").GetProperty("cpf").GetString());
        Assert.True(payload.RootElement.GetProperty("returnedAt").GetDateTimeOffset() <= DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task ACardRefundWithoutTheAcquirer_StaysOwed_AndNothingLeavesTheDrawer()
    {
        _sefaz.Down = true;
        var register = await OpenRegisterAsync("011");
        var saleId = Guid.CreateVersion7();
        await _checkout.RunAsync(new CheckoutRequest(saleId, register,
            [new CartLineRequest("7891000100103", 1), new CartLineRequest("7891000200200", 3)],
            [new TenderRequest("debit", 23.88m, "OFFLINE-1", "TX-1", "A1")]));

        var returned = await _returns.RunAsync(CoffeeBack(Guid.CreateVersion7(), saleId, register));

        Assert.Equal(201, returned.Status);
        var answer = JsonSerializer.Deserialize<ReturnResponse>(returned.Json!, Web)!;
        Assert.Equal([new ReturnRefundResponse("debit", 12.90m, "refund_failed")], answer.Refunds);
        Assert.Equal(100m, await ExpectedAsync(_db, register, RetailFlow.SharedKernel.Payments.PaymentMethod.Cash));
        Assert.Equal(23.88m, await ExpectedAsync(_db, register, RetailFlow.SharedKernel.Payments.PaymentMethod.Debit));
    }

    [Fact]
    public async Task AReturnTheRulesRefuse_LeavesNothingBehind()
    {
        var register = await OpenRegisterAsync("012");
        var saleId = Guid.CreateVersion7();
        await _checkout.RunAsync(Cart(saleId, register));
        var pending = (await _outbox.PendingAsync(50)).Count;

        var noCpf = await _returns.RunAsync(CoffeeBack(Guid.CreateVersion7(), saleId, register, Consumer with { Cpf = "11111111111" }));
        var unknownSale = await _returns.RunAsync(CoffeeBack(Guid.CreateVersion7(), Guid.CreateVersion7(), register));
        var unknownReason = await _returns.RunAsync(new ReturnRequest(Guid.CreateVersion7(), saleId, register, [new ReturnItemRequest(1, 1m, "bored")], Consumer: Consumer));

        Assert.Equal((422, "returns.invalid_cpf"), (noCpf.Status, noCpf.Title));
        Assert.DoesNotContain("11111111111", noCpf.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal((404, "returns.sale_not_found"), (unknownSale.Status, unknownSale.Title));
        Assert.Equal((422, "returns.unknown_reason"), (unknownReason.Status, unknownReason.Title));
        Assert.Equal(pending, (await _outbox.PendingAsync(50)).Count);
        Assert.Equal(123.88m, await ExpectedAsync(_db, register, RetailFlow.SharedKernel.Payments.PaymentMethod.Cash));
    }

    /// <summary>The coffee (12.90 of credit) back for two coffees (25.80): the credit and 12.90 in cash.</summary>
    private static ExchangeRequest TwoCoffeesForOne(Guid exchangeId, Guid soldId, string register, Guid newSaleId, string product = "7891000100103", decimal credit = 12.90m) => new(
        exchangeId,
        CoffeeBack(Guid.CreateVersion7(), soldId, register),
        new CheckoutRequest(newSaleId, register, [new CartLineRequest(product, 2)], [new TenderRequest("store_credit", credit), new TenderRequest("cash", 25.80m - credit)]));

    [Fact]
    public async Task WithTheNetworkDown_AnExchange_IsAReturnAndASale_SentAsOne()
    {
        _sefaz.Down = true;
        _cloud.Down = true;
        var register = await OpenRegisterAsync("020");
        var soldId = Guid.CreateVersion7();
        await _checkout.RunAsync(Cart(soldId, register));
        var (exchangeId, newSaleId) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        var body = TwoCoffeesForOne(exchangeId, soldId, register, newSaleId);
        var exchanged = await _exchanges.RunAsync(body);
        var replay = await _exchanges.RunAsync(body);

        Assert.Equal((201, 200), (exchanged.Status, replay.Status));
        Assert.Equal(exchanged.Json, replay.Json);
        var answer = JsonSerializer.Deserialize<ExchangeResponse>(exchanged.Json!, Web)!;
        Assert.Equal([new ReturnRefundResponse("store_credit", 12.90m, "refunded")], answer.Return.Refunds);
        Assert.Equal(("contingency", 25.80m), (answer.Sale.Emission, answer.Sale.Total));
        Assert.Single(await _documents.OfSaleAsync(newSaleId), d => d.IsContingency); // issued once - the replay did not issue again

        // The credit came in and went out on the same session; only the difference is cash.
        Assert.Equal(136.78m, await ExpectedAsync(_db, register, RetailFlow.SharedKernel.Payments.PaymentMethod.Cash));
        Assert.Equal(0m, await ExpectedAsync(_db, register, RetailFlow.SharedKernel.Payments.PaymentMethod.StoreCredit));

        // The coffee is gone from the sale: a plain return of it is refused, still offline.
        var again = await _returns.RunAsync(CoffeeBack(Guid.CreateVersion7(), soldId, register));
        Assert.Equal((409, "returns.more_than_sold"), (again.Status, again.Title));

        _cloud.Down = false;
        await _sync.RunOnceAsync();
        Assert.Equal(
            [LocalApiEndpoints.SessionOpenedType, LocalApiEndpoints.SaleCompletedType, LocalApiEndpoints.ExchangeCompletedType],
            _cloud.Received.Select(m => m.Type));
        using var payload = JsonDocument.Parse(_cloud.Payloads[LocalApiEndpoints.ExchangeCompletedType]);
        Assert.Equal(exchangeId, payload.RootElement.GetProperty("exchangeId").GetGuid());
        Assert.Equal(soldId, payload.RootElement.GetProperty("return").GetProperty("saleId").GetGuid());
        Assert.Equal(newSaleId, payload.RootElement.GetProperty("sale").GetProperty("saleId").GetGuid());
    }

    [Fact]
    public async Task WhenTheNewSaleIsRefused_TheReturnDoesNotHappenEither()
    {
        var register = await OpenRegisterAsync("021");
        var soldId = Guid.CreateVersion7();
        await _checkout.RunAsync(Cart(soldId, register));
        var pending = (await _outbox.PendingAsync(50)).Count;

        var unpriced = await _exchanges.RunAsync(TwoCoffeesForOne(Guid.CreateVersion7(), soldId, register, Guid.CreateVersion7(), product: "0000000000000"));
        var shortCredit = await _exchanges.RunAsync(TwoCoffeesForOne(Guid.CreateVersion7(), soldId, register, Guid.CreateVersion7(), credit: 10m));

        Assert.Equal((422, "sales.unpriced"), (unpriced.Status, unpriced.Title));
        Assert.Equal((422, "exchanges.credit_mismatch"), (shortCredit.Status, shortCredit.Title));
        Assert.Equal(pending, (await _outbox.PendingAsync(50)).Count);
        Assert.Equal(123.88m, await ExpectedAsync(_db, register, RetailFlow.SharedKernel.Payments.PaymentMethod.Cash));

        // Nothing of the refused attempts holds the coffee.
        Assert.Equal(201, (await _returns.RunAsync(CoffeeBack(Guid.CreateVersion7(), soldId, register))).Status);
    }

    private async Task<Guid> OpenSessionAsync(string register)
    {
        var sessionId = Guid.CreateVersion7();
        var opened = await _desk.OpenAsync(new OpenSessionRequest(sessionId, register, Guid.CreateVersion7(), DateOnly.FromDateTime(DateTime.Today), 100m));
        Assert.Equal(201, opened.Status);
        return sessionId;
    }

    [Fact]
    public async Task WithTheNetworkDown_TheDrawerIsCountedBlind_AndTheCloseReachesTheCloud()
    {
        _sefaz.Down = true;
        _cloud.Down = true;
        var sessionId = await OpenSessionAsync("030");
        await _checkout.RunAsync(Cart(Guid.CreateVersion7(), "030")); // keeps 23.88 in cash

        var sangria = await _drawer.MoveAsync(sessionId, new CashMovementRequest("withdrawal", 50m, "cofre", Guid.CreateVersion7()));
        var closing = await _drawer.BeginClosingAsync(sessionId);

        Assert.Equal((200, 200), (sangria.Status, closing.Status));
        Assert.DoesNotContain("expected", closing.Json!, StringComparison.OrdinalIgnoreCase); // blind: nothing to copy back
        var sold = await _checkout.RunAsync(Cart(Guid.CreateVersion7(), "030"));
        Assert.Equal((409, "cashier.session_not_open"), (sold.Status, sold.Title)); // no sales while counting

        // Declared first; only the answer shows what was expected: 100 + 23.88 - 50.
        var counted = await _drawer.CountAsync(sessionId, new CashCountRequest(new Dictionary<string, decimal> { ["cash"] = 70m }));
        Assert.Equal(200, counted.Status);
        var line = Assert.Single(JsonSerializer.Deserialize<CashCountResponse>(counted.Json!, Web)!.Counts);
        Assert.Equal(new CashCountLine("cash", 70m, 73.88m, -3.88m), line);

        var closed = await _drawer.CloseAsync(sessionId, new CashCloseRequest());
        var retried = await _drawer.CloseAsync(sessionId, new CashCloseRequest());
        Assert.Equal((201, 200), (closed.Status, retried.Status));
        Assert.Equal(closed.Json, retried.Json);

        _cloud.Down = false;
        await _sync.RunOnceAsync();
        Assert.Equal(LocalApiEndpoints.SessionClosedType, _cloud.Received[^1].Type);
        using var payload = JsonDocument.Parse(_cloud.Payloads[LocalApiEndpoints.SessionClosedType]);
        Assert.Equal(70m, payload.RootElement.GetProperty("declared").GetProperty("cash").GetDecimal());
        Assert.Equal("withdrawal", payload.RootElement.GetProperty("movements")[0].GetProperty("kind").GetString());
        Assert.False(payload.RootElement.TryGetProperty("expected", out _));
    }

    [Fact]
    public async Task ADifferenceAboveTheTolerance_ClosesOnlyWithAJustification()
    {
        var sessionId = await OpenSessionAsync("031");
        await _drawer.BeginClosingAsync(sessionId);
        await _drawer.CountAsync(sessionId, new CashCountRequest(new Dictionary<string, decimal> { ["cash"] = 80m }));

        var unexplained = await _drawer.CloseAsync(sessionId, new CashCloseRequest());
        var explained = await _drawer.CloseAsync(sessionId, new CashCloseRequest("troco dado a mais, conferido com o gerente"));

        Assert.Equal((422, "cashier.justification_required"), (unexplained.Status, unexplained.Title));
        Assert.Equal(201, explained.Status);
        Assert.Contains("troco dado a mais", explained.Json!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheCount_IsDeclaredOnce()
    {
        var sessionId = await OpenSessionAsync("032");
        await _drawer.BeginClosingAsync(sessionId);
        await _drawer.CountAsync(sessionId, new CashCountRequest(new Dictionary<string, decimal> { ["cash"] = 90m }));

        // Having seen the expected 100, the operator cannot declare again and copy it back.
        var again = await _drawer.CountAsync(sessionId, new CashCountRequest(new Dictionary<string, decimal> { ["cash"] = 100m }));

        Assert.Equal((409, "cashier.already_counted"), (again.Status, again.Title));
    }

    [Fact]
    public async Task TheDaysManifest_GoesOnceTheLastDrawerOfTheDayIsClosed_AndOnlyOnce()
    {
        var sessionId = await OpenSessionAsync("040");
        var saleId = Guid.CreateVersion7();
        await _checkout.RunAsync(Cart(saleId, "040"));
        var tomorrow = new DateTimeOffset(DateOnly.FromDateTime(DateTime.Today).AddDays(1), new TimeOnly(12, 0), TimeSpan.Zero);
        // An hour after opening, as far as the forgotten-till rule is concerned: nowhere near its limit.
        var endOfDay = EndOfDayAt(tomorrow, sinceOpening: TimeSpan.FromHours(1));

        // Past midnight with the till still open: the day is not over.
        Assert.Equal(0, await endOfDay.RunOnceAsync());

        await _drawer.BeginClosingAsync(sessionId);
        await _drawer.CountAsync(sessionId, new CashCountRequest(new Dictionary<string, decimal> { ["cash"] = 123.88m }));
        await _drawer.CloseAsync(sessionId, new CashCloseRequest());

        Assert.Equal(1, await endOfDay.RunOnceAsync());
        Assert.Equal(0, await endOfDay.RunOnceAsync());

        var manifest = Assert.Single(await _outbox.PendingAsync(50), m => m.Type == EndOfDay.DayClosedType);
        using var payload = JsonDocument.Parse(manifest.Payload);
        var sale = Assert.Single(payload.RootElement.GetProperty("sales").EnumerateArray());
        Assert.Equal((saleId, 23.88m), (sale.GetProperty("saleId").GetGuid(), sale.GetProperty("total").GetDecimal()));

        // Behind every message of the day: the cloud audits after it has everything.
        Assert.Equal(EndOfDay.DayClosedType, (await _outbox.PendingAsync(50))[^1].Type);
    }

    [Fact]
    public async Task AForgottenTill_IsClosedWithoutACount_SoItsDayCanClose()
    {
        var sessionId = await OpenSessionAsync("041");
        await _checkout.RunAsync(Cart(Guid.CreateVersion7(), "041"));
        var tomorrow = new DateTimeOffset(DateOnly.FromDateTime(DateTime.Today).AddDays(1), new TimeOnly(12, 0), TimeSpan.Zero);

        // Nobody closed it, and the limit (20 h by default) has passed: closed, flagged as automatic, and the day goes.
        Assert.Equal(1, await EndOfDayAt(tomorrow, sinceOpening: TimeSpan.FromHours(21)).RunOnceAsync());

        var loaded = await new EdgeCashSessions(_db).GetAsync(RetailFlow.Cashier.CashSessionId.From(sessionId));
        Assert.Equal((RetailFlow.Cashier.CashSessionStatus.Closed, true), (loaded!.Session.Status, loaded.Session.AutoClosed));

        var closed = Assert.Single(await _outbox.PendingAsync(50), m => m.Type == LocalApiEndpoints.SessionClosedType);
        using var payload = JsonDocument.Parse(closed.Payload);
        Assert.True(payload.RootElement.GetProperty("autoClosed").GetBoolean());
        Assert.Empty(payload.RootElement.GetProperty("declared").EnumerateObject());

        // The close went to the cloud before the manifest of its day.
        var types = (await _outbox.PendingAsync(50)).Select(m => m.Type).ToList();
        Assert.True(types.IndexOf(LocalApiEndpoints.SessionClosedType) < types.IndexOf(EndOfDay.DayClosedType));
    }

    // The day is judged at <paramref name="now"/>; the forgotten-till rule sees <paramref name="sinceOpening"/> since the till opened.
    private EndOfDay EndOfDayAt(DateTimeOffset now, TimeSpan sinceOpening)
    {
        var tills = new ForgottenTills(new EdgeCashSessions(_db), _outbox, _db, _options, new FixedClock(DateTimeOffset.UtcNow + sinceOpening),
            NullLogger<ForgottenTills>.Instance);
        return new EndOfDay(new EdgeSales(_db), new EdgeCashSessions(_db), _outbox, _db, tills, _options, new FixedClock(now), NullLogger<EndOfDay>.Instance);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    /// <summary>SEFAZ that can be switched off; when on, authorizes and answers "not found" for keys it never received.</summary>
    private sealed class SwitchableSefaz : ISefazClient
    {
        private readonly HashSet<string> _received = [];

        public bool Down { get; set; }

        public int Authorizations { get; private set; }

        public Task<SefazAnswer> AuthorizeAsync(string signedNfeXml, long batchId, CancellationToken cancellationToken = default)
        {
            if (Down) return Task.FromResult(SefazAnswer.Unreachable("TaskCanceledException"));
            Authorizations++;
            var key = System.Xml.Linq.XDocument.Parse(signedNfeXml).Descendants(NfceXmlBuilder.Ns + "infNFe").Single().Attribute("Id")!.Value[3..];
            _received.Add(key);
            return Task.FromResult(new SefazAnswer(true, SefazStatus.Authorized, "Autorizado o uso da NF-e", "1352600000" + Authorizations.ToString("00000", System.Globalization.CultureInfo.InvariantCulture)));
        }

        public Task<SefazAnswer> ConsultAsync(AccessKey key, CancellationToken cancellationToken = default) => Task.FromResult(
            Down ? SefazAnswer.Unreachable("down")
            : _received.Contains(key.Value) ? new SefazAnswer(true, SefazStatus.Authorized, "Autorizado", "P")
            : new SefazAnswer(true, SefazStatus.NotFound, "NF-e nao consta na base de dados da SEFAZ"));

        public Task<SefazAnswer> StatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(
            Down ? SefazAnswer.Unreachable("down") : new SefazAnswer(true, SefazStatus.ServiceRunning, "Servico em operacao"));

        public Task<SefazAnswer> SendEventAsync(string signedEventXml, long batchId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SefazAnswer(true, SefazStatus.EventRegistered, "Evento registrado", "E1"));

        public Task<SefazAnswer> InutilizeAsync(string signedInutilizationXml, CancellationToken cancellationToken = default) => Task.FromResult(
            Down ? SefazAnswer.Unreachable("down") : new SefazAnswer(true, SefazStatus.Inutilized, "Inutilizacao homologada", "I1"));
    }

    /// <summary>The cloud behind the gateway: sync accepts everything; no catalog delta; no lease needed.</summary>
    private sealed class SwitchableCloud : IHttpClientFactory
    {
        public bool Down { get; set; }

        public List<(long Id, string Type)> Received { get; } = [];

        public Dictionary<string, string> Payloads { get; } = [];

        public List<Archived> Archived { get; } = [];

        public HttpStatusCode ArchiveStatus { get; set; } = HttpStatusCode.OK;

        /// <summary>The cloud's customer replica, by CPF.</summary>
        public Dictionary<string, CloudCustomer> Customers { get; } = [];

        public List<string> LookupUrls { get; } = [];

        public HttpClient CreateClient(string name) => new(new Handler(this)) { BaseAddress = new Uri("http://gateway.test/") };

        private sealed class Handler(SwitchableCloud cloud) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                if (cloud.Down) throw new HttpRequestException("No route to host");
                if (request.RequestUri!.AbsolutePath.EndsWith(CloudSyncWorker.SyncPath, StringComparison.Ordinal))
                {
                    var batch = await request.Content!.ReadFromJsonAsync<List<Pushed>>(cancellationToken);
                    cloud.Received.AddRange(batch!.Select(m => (m.Id, m.Type)));
                    foreach (var m in batch!) cloud.Payloads[m.Type] = m.Payload;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new SyncResponse([.. batch!.Select(m => new SyncResult(m.Id, 201, null))])),
                    };
                }

                if (request.RequestUri.AbsolutePath.EndsWith(CloudSyncWorker.ArchivePath, StringComparison.Ordinal))
                {
                    if (cloud.ArchiveStatus != HttpStatusCode.OK) return new HttpResponseMessage(cloud.ArchiveStatus);
                    var document = await request.Content!.ReadFromJsonAsync<Archived>(cancellationToken);
                    cloud.Archived.Add(document!);
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { xmlUri = $"t/{document!.AccessKey}.xml" }) };
                }

                if (request.RequestUri.AbsolutePath.EndsWith(CloudCustomerLookup.Path, StringComparison.Ordinal))
                {
                    cloud.LookupUrls.Add(request.RequestUri.PathAndQuery);
                    var asked = await request.Content!.ReadFromJsonAsync<Dictionary<string, string>>(cancellationToken);
                    return cloud.Customers.TryGetValue(asked!["document"], out var known)
                        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(known) }
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
        }

        private sealed record Pushed(long Id, Guid AggregateId, string Type, string Payload);
    }

    private sealed record Archived(Guid StoreId, string AccessKey, Guid SaleId, string Protocol, string Xml);
}
