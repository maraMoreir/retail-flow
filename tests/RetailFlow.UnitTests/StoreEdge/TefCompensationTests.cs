using Microsoft.AspNetCore.Http;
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
using RetailFlow.StoreEdge.Tef;

namespace RetailFlow.UnitTests.StoreEdge;

/// <summary>
/// ADR-0016, step 3's compensation at the store: a card charged and never turned into a
/// sale goes back to the customer - once, however many passes - and a sale that shows up
/// afterwards with that charge is refused before its NFC-e. A charge a sale took, or one
/// still being worked on at the till, is never touched.
/// </summary>
public sealed class TefCompensationTests : IAsyncLifetime
{
    private const string Coffee = "7891000100103";
    private static readonly TimeSpan Abandoned = TefCompensationSettings.Default.AbandonedAfter;
    private static readonly Guid DeviceGuid = Guid.CreateVersion7();

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rf-edge-tefcomp-{Guid.NewGuid():N}.db");
    private readonly IOptions<EdgeOptions> _options = Options.Create(new EdgeOptions { StoreId = Guid.CreateVersion7(), DeviceId = DeviceGuid });
    private readonly FiscalSettings _fiscal = new() { Csc = "CSC-HOMOLOGACAO" };
    private readonly Clock _time = new(DateTimeOffset.UtcNow);
    private readonly Concentrator _concentrator = new();

    private RetailFlow.StoreEdge.Storage.LocalDatabase _db = null!;
    private TefAdapter _tef = null!;
    private Checkout _checkout = null!;

    public async Task InitializeAsync()
    {
        _db = EdgeTestDatabase.Create(_file);
        await _db.EnsureCreatedAsync();
        var numbers = new NumberRangeStore(_db, DeviceId.From(DeviceGuid));
        await numbers.SaveLeaseAsync(NumberRange.Lease(DeviceId.From(DeviceGuid), 65, _fiscal.Series, 1, 1000));
        var catalog = new EdgeCatalog(_db);
        await catalog.ApplyAsync(new CatalogDelta("w1",
            [new ReplicatedProduct(Coffee, "CAFE TORRADO 500G", Coffee, "UN", new TaxClassification("09012100", null, 0, "5102", IcmsTreatment.Taxed, 18m))],
            [new PriceRuleDocument("list-cafe", "list", null, DateTimeOffset.UtcNow.AddYears(-1), null, Coffee, 18.90m)],
            []));

        var sessions = new EdgeCashSessions(_db);
        var outbox = new LocalOutbox(_db);
        var documents = new EdgeFiscalDocuments(_db);
        _tef = new TefAdapter(_concentrator, _db, _time);
        var emitter = new NfceEmitter(_fiscal, numbers, new TestCertificate(), new DownSefaz(), new ContingencyController(), documents, TimeProvider.System);
        _checkout = new Checkout(new EdgeSales(_db), new EdgeCustomers(_db), sessions, catalog, emitter, documents, _fiscal, outbox, _db, _options, TimeProvider.System, tef: _tef);
        await new CashDesk(sessions, outbox, _db, _options, TimeProvider.System)
            .OpenAsync(new OpenSessionRequest(Guid.CreateVersion7(), "CX01", Guid.CreateVersion7(), DateOnly.FromDateTime(DateTime.Today), 50m));
    }

    public Task DisposeAsync()
    {
        EdgeTestDatabase.Delete(_db, _file);
        return Task.CompletedTask;
    }

    private Task<TefReference> ChargeAsync() =>
        _tef.AuthorizeAsync(new TefRequest(IdempotencyKey.From(Guid.CreateVersion7()), new Money(18.90m, Currency.BRL), "credit"));

    private static CheckoutRequest SalePaidBy(TefReference card) => new(Guid.CreateVersion7(), "CX01", [new CartLineRequest(Coffee, 1)],
        [new TenderRequest("credit", 18.90m, card.AcquirerNsu, card.ConcentratorTransactionId, card.AuthorizationCode)]);

    [Fact]
    public async Task AChargeNoSaleTook_IsReversedOnce_TheOneASaleTookIsNot()
    {
        var abandoned = await ChargeAsync();
        var sold = await ChargeAsync();
        Assert.Equal(StatusCodes.Status201Created, (await _checkout.RunAsync(SalePaidBy(sold))).Status);

        _time.Advance(Abandoned - TimeSpan.FromMinutes(1));
        Assert.Equal(new TefReversalPass(0, 0), await _tef.ReverseAbandonedAsync(Abandoned)); // not yet

        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(new TefReversalPass(1, 0), await _tef.ReverseAbandonedAsync(Abandoned));
        Assert.Equal(new TefReversalPass(0, 0), await _tef.ReverseAbandonedAsync(Abandoned)); // once

        Assert.Equal([abandoned.ConcentratorTransactionId], _concentrator.Refunded);
    }

    [Fact]
    public async Task ASaleStillBeingWorkedOn_KeepsItsCharge_ButOneArrivingAfterTheReversalIsRefusedBeforeItsNfce()
    {
        var card = await ChargeAsync();

        // The till priced and sent it, the sale failed for something else, the operator is still on it.
        _time.Advance(Abandoned - TimeSpan.FromMinutes(5));
        await _tef.HoldAsync([card]);
        _time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(0, (await _tef.ReverseAbandonedAsync(Abandoned)).Reversed); // seen five minutes ago

        _time.Advance(Abandoned);
        Assert.Equal(1, (await _tef.ReverseAbandonedAsync(Abandoned)).Reversed);
        var documents = await CountAsync("SELECT count(*) FROM fiscal_documents");

        var late = await _checkout.RunAsync(SalePaidBy(card));

        Assert.Equal((409, "payments.capture_reversed"), (late.Status, late.Title));
        Assert.Equal(documents, await CountAsync("SELECT count(*) FROM fiscal_documents")); // no NFC-e for money given back
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM sales_sales"));
    }

    [Fact]
    public async Task ARefundTheAcquirerDoesNotConfirm_StaysOwed_AndIsRetriedUnderTheSameKey()
    {
        await ChargeAsync();
        _time.Advance(Abandoned + TimeSpan.FromMinutes(1));
        _concentrator.Down = true;

        Assert.Equal(new TefReversalPass(0, 1), await _tef.ReverseAbandonedAsync(Abandoned));

        _concentrator.Down = false;
        Assert.Equal(new TefReversalPass(1, 0), await _tef.ReverseAbandonedAsync(Abandoned));
        Assert.Single(_concentrator.Refunded);
        Assert.Single(_concentrator.RefundKeys.Distinct()); // the failed attempt and the good one: one key, one refund
    }

    [Fact]
    public async Task AReversalThatFailed_IsListedAsOwed_UntilTheStoreGetsItBack()
    {
        var card = await ChargeAsync();
        _time.Advance(Abandoned + TimeSpan.FromMinutes(1));
        Assert.Empty(await _tef.OwedReversalsAsync()); // abandoned, but not tried yet

        _concentrator.Down = true;
        await _tef.ReverseAbandonedAsync(Abandoned);

        var owed = Assert.Single(await _tef.OwedReversalsAsync());
        Assert.Equal((card.ConcentratorTransactionId, card.AcquirerNsu, 18.90m), (owed.ConcentratorId, owed.AcquirerNsu, owed.Amount));
        Assert.NotNull(owed.Problem);

        _concentrator.Down = false;
        await _tef.ReverseAbandonedAsync(Abandoned);
        Assert.Empty(await _tef.OwedReversalsAsync()); // refunded by the store's own retry: off the queue
    }

    [Fact]
    public async Task AReversalTheBackOfficeConcluded_IsNeverRetried_AndNoSaleCanUseTheCharge()
    {
        var card = await ChargeAsync();
        _time.Advance(Abandoned + TimeSpan.FromMinutes(1));
        _concentrator.Down = true;
        await _tef.ReverseAbandonedAsync(Abandoned);

        await _tef.StopReversalsAsync([card.ConcentratorTransactionId]);
        _concentrator.Down = false;

        Assert.Equal(new TefReversalPass(0, 0), await _tef.ReverseAbandonedAsync(Abandoned));
        Assert.Empty(_concentrator.Refunded); // the customer got it back once, from the back office
        Assert.Empty(await _tef.OwedReversalsAsync());
        var late = await _checkout.RunAsync(SalePaidBy(card));
        Assert.Equal((409, "payments.capture_reversed"), (late.Status, late.Title));
    }

    [Fact]
    public async Task ACardChargePayingASale_CannotPayASecond()
    {
        var card = await ChargeAsync();
        Assert.Equal(StatusCodes.Status201Created, (await _checkout.RunAsync(SalePaidBy(card))).Status);

        var second = await _checkout.RunAsync(SalePaidBy(card));

        Assert.Equal((409, "payments.capture_used"), (second.Status, second.Title));
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = await _db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private sealed class Concentrator : ITefConcentrator
    {
        private int _n;

        public bool Down { get; set; }

        public List<string> Refunded { get; } = [];

        public List<string> RefundKeys { get; } = [];

        public Task<TefReference> AuthorizeAsync(TefRequest request, CancellationToken cancellationToken = default)
        {
            _n++;
            return Task.FromResult(new TefReference("NSU" + _n, "TX" + _n, "AUTH" + _n));
        }

        public Task<TefReference> RefundAsync(TefRefundRequest request, CancellationToken cancellationToken = default)
        {
            RefundKeys.Add(request.Key.ToString());
            if (Down) throw new TefUnavailableException("acquirer unreachable");
            Refunded.Add(request.Original.ConcentratorTransactionId);
            return Task.FromResult(new TefReference("EST" + Refunded.Count, "EST-" + request.Original.ConcentratorTransactionId));
        }
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class DownSefaz : ISefazClient
    {
        public Task<SefazAnswer> AuthorizeAsync(string signedNfeXml, long batchId, CancellationToken cancellationToken = default) => Task.FromResult(SefazAnswer.Unreachable("down"));

        public Task<SefazAnswer> ConsultAsync(AccessKey key, CancellationToken cancellationToken = default) => Task.FromResult(SefazAnswer.Unreachable("down"));

        public Task<SefazAnswer> StatusAsync(CancellationToken cancellationToken = default) => Task.FromResult(SefazAnswer.Unreachable("down"));

        public Task<SefazAnswer> SendEventAsync(string signedEventXml, long batchId, CancellationToken cancellationToken = default) => Task.FromResult(SefazAnswer.Unreachable("down"));

        public Task<SefazAnswer> InutilizeAsync(string signedInutilizationXml, CancellationToken cancellationToken = default) => Task.FromResult(SefazAnswer.Unreachable("down"));
    }
}
