using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using RetailFlow.Coordination.Partitioning;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.Fiscal.Taxation;
using RetailFlow.Payments;
using RetailFlow.Returns;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;
using RetailFlow.StoreEdge;
using RetailFlow.StoreEdge.Cashier;
using RetailFlow.StoreEdge.Catalog;
using RetailFlow.StoreEdge.Customers;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.LocalApi;
using RetailFlow.StoreEdge.Outbox;
using RetailFlow.StoreEdge.Returns;
using RetailFlow.StoreEdge.Sales;
using RetailFlow.StoreEdge.Tef;

namespace RetailFlow.UnitTests.StoreEdge;

/// <summary>
/// What the till asks before it posts a return at the counter: the sale found from the
/// receipt in the customer's hand, the refund plan the rules will produce, and the card
/// refund done at the acquirer against the original capture.
/// </summary>
public sealed class ReturnCounterTests : IAsyncLifetime
{
    private const string Coffee = "7891000100103";
    private const string Milk = "7891000200200";

    private static readonly Guid StoreGuid = Guid.CreateVersion7();
    private static readonly Guid DeviceGuid = Guid.CreateVersion7();
    private static readonly Counterparty Consumer = new("52998224725", "CLIENTE DE TESTE", "Praca da Se", "1", "Se", 3550308, "Sao Paulo", "SP", "01001000");

    private readonly string _file = Path.Combine(Path.GetTempPath(), $"rf-edge-returns-{Guid.NewGuid():N}.db");
    private readonly IOptions<EdgeOptions> _options = Options.Create(new EdgeOptions { StoreId = StoreGuid, DeviceId = DeviceGuid });
    private readonly FiscalSettings _fiscal = new() { Csc = "CSC-HOMOLOGACAO" };

    private RetailFlow.StoreEdge.Storage.LocalDatabase _db = null!;
    private ReturnCounter _counter = null!;
    private Guid _saleId;
    private string _accessKey = null!;
    private string _transactionKey = null!;

    public async Task InitializeAsync()
    {
        _db = EdgeTestDatabase.Create(_file);
        await _db.EnsureCreatedAsync();

        var numbers = new NumberRangeStore(_db, DeviceId.From(DeviceGuid));
        await numbers.SaveLeaseAsync(NumberRange.Lease(DeviceId.From(DeviceGuid), 65, _fiscal.Series, 1, 1000));

        var catalog = new EdgeCatalog(_db);
        var since = DateTimeOffset.UtcNow.AddYears(-1);
        await catalog.ApplyAsync(new CatalogDelta("w1",
            [
                new ReplicatedProduct(Coffee, "CAFE TORRADO 500G", Coffee, "UN", new TaxClassification("09012100", null, 0, "5102", IcmsTreatment.Taxed, 18m)),
                new ReplicatedProduct(Milk, "LEITE UHT INTEGRAL 1L", null, "UN", new TaxClassification("04012010", null, 0, "5102", IcmsTreatment.Taxed, 7m)),
            ],
            [
                new PriceRuleDocument("list-cafe", "list", null, since, null, Coffee, 18.90m),
                new PriceRuleDocument("list-leite", "list", null, since, null, Milk, 5.00m),
            ],
            []));

        var sessions = new EdgeCashSessions(_db);
        var outbox = new LocalOutbox(_db);
        var documents = new EdgeFiscalDocuments(_db);
        var sales = new EdgeSales(_db);
        var returns = new EdgeReturns(_db);
        var desk = new CashDesk(sessions, outbox, _db, _options, TimeProvider.System);
        var emitter = new NfceEmitter(_fiscal, numbers, new TestCertificate(), new DownSefaz(), new ContingencyController(), documents, TimeProvider.System);
        var checkout = new Checkout(sales, new EdgeCustomers(_db), sessions, catalog, emitter, documents, _fiscal, outbox, _db, _options, TimeProvider.System);
        var tef = new TefAdapter(new SimulatedConcentrator(TimeProvider.System), _db, TimeProvider.System);
        var returnDesk = new ReturnDesk(sales, sessions, returns, new ReturnLocks(), outbox, _db, ReturnSettings.Default, _options, TimeProvider.System);
        _counter = new ReturnCounter(sales, returns, catalog, returnDesk, tef, _db, ReturnSettings.Default, _fiscal, TimeProvider.System);

        await desk.OpenAsync(new OpenSessionRequest(Guid.CreateVersion7(), "CX01", Guid.CreateVersion7(), DateOnly.FromDateTime(DateTime.Today), 100m));
        var card = await tef.AuthorizeAsync(new TefRequest(RetailFlow.Coordination.Idempotency.IdempotencyKey.From(Guid.NewGuid()), new Money(20m, Currency.BRL), "debit"));

        // Coffee 18.90 + 2 milk 10.00 = 28.90: 20.00 on debit, 10.00 cash, 1.10 change.
        _saleId = Guid.CreateVersion7();
        var sold = await checkout.RunAsync(new CheckoutRequest(_saleId, "CX01",
            [new CartLineRequest(Coffee, 1), new CartLineRequest(Milk, 2)],
            [new TenderRequest("debit", 20m, card.AcquirerNsu, card.ConcentratorTransactionId, card.AuthorizationCode), new TenderRequest("cash", 10m)]));
        Assert.Equal(StatusCodes.Status201Created, sold.Status);
        using var receipt = JsonDocument.Parse(sold.Json!);
        _accessKey = receipt.RootElement.GetProperty("accessKey").GetString()!;
        _transactionKey = receipt.RootElement.GetProperty("transactionKey").GetString()!;
    }

    public Task DisposeAsync()
    {
        EdgeTestDatabase.Delete(_db, _file);
        return Task.CompletedTask;
    }

    private static T Value<T>(IResult result) => Assert.IsType<Ok<T>>(result).Value!;

    private static int StatusOf(IResult result) => Assert.IsType<ProblemHttpResult>(result).StatusCode;

    private async Task<ReturnableSale> LookupAsync(string q) => Value<ReturnableSale>(await _counter.LookupAsync(q, CancellationToken.None));

    private ReturnRequest Return(params ReturnItemRequest[] items) => new(Guid.CreateVersion7(), _saleId, "CX01", items, Consumer: Consumer);

    [Fact]
    public async Task TheSale_IsFound_ByAccessKey_ByTransactionKey_AndByRegisterAndNumber()
    {
        var spaced = string.Join(' ', _accessKey.Chunk(4).Select(c => new string(c)));

        Assert.Equal(_saleId, (await LookupAsync(spaced)).SaleId);
        Assert.Equal(_saleId, (await LookupAsync(_transactionKey)).SaleId);
        Assert.Equal(_saleId, (await LookupAsync("cx01-1")).SaleId);
        Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await _counter.LookupAsync("CX01/99", CancellationToken.None)));
        Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await _counter.LookupAsync("", CancellationToken.None)));
    }

    [Fact]
    public async Task AReceiptOfAnotherStore_IsRefusedAsSuch_NotAsUnknown()
    {
        // Same key, another issuer: digits 7-20 are the CNPJ.
        var otherIssuer = _accessKey[..6] + "98765432000198" + _accessKey[20..];
        var refused = Assert.IsType<ProblemHttpResult>(await _counter.LookupAsync(otherIssuer, CancellationToken.None));
        Assert.Equal((StatusCodes.Status409Conflict, "returns.other_store"), (refused.StatusCode, refused.ProblemDetails.Title));
        Assert.Contains("98765432000198", refused.ProblemDetails.Detail, StringComparison.Ordinal);

        // This store's own CNPJ, a key this Edge never saw (older than its database): still "not found".
        var ownButUnknown = _accessKey[..^4] + "0000";
        Assert.Equal(StatusCodes.Status404NotFound, StatusOf(await _counter.LookupAsync(ownButUnknown, CancellationToken.None)));
    }

    [Fact]
    public async Task TheSale_ShowsWhatCanComeBack_AndCashNetOfChange()
    {
        var sale = await LookupAsync("CX01/1");

        Assert.Equal(_accessKey, sale.AccessKey);
        Assert.Equal(["CAFE TORRADO 500G", "LEITE UHT INTEGRAL 1L"], sale.Lines.Select(l => l.Description));
        Assert.Equal(2m, sale.Lines.Single(l => l.Product == Milk).Returnable);
        Assert.Equal([("debit", 20m), ("cash", 8.90m)], sale.Payments.Select(p => (p.Method, p.Amount)));
        Assert.Equal(_fiscal.CityCode, sale.Store.CityCode); // prefills the consumer's address
    }

    [Fact]
    public async Task ThePreview_GivesTheRefundPlan_ElectronicFirst_AndWritesNothing()
    {
        var preview = Value<ReturnPreview>(await _counter.PreviewAsync(
            Return(new ReturnItemRequest(1, 1, "defect"), new ReturnItemRequest(2, 1, "regret")), CancellationToken.None));

        Assert.Equal(23.90m, preview.Total);
        Assert.Equal(
            [new ReturnPreviewShare(0, "debit", 20m, NeedsAcquirer: true), new ReturnPreviewShare(1, "cash", 3.90m, NeedsAcquirer: false)],
            preview.Refunds);
        Assert.Equal(2m, (await LookupAsync("CX01/1")).Lines.Single(l => l.Product == Milk).Returnable);
    }

    [Fact]
    public async Task ThePreview_AppliesTheSameRules_AsTheReturn()
    {
        var tooMany = await _counter.PreviewAsync(Return(new ReturnItemRequest(2, 3, "regret")), CancellationToken.None);
        Assert.Equal("returns.more_than_sold", Assert.IsType<ProblemHttpResult>(tooMany).ProblemDetails.Title);
    }

    [Fact]
    public async Task ACardRefund_GoesAgainstTheOriginalCapture_AndARetryDoesNotRefundTwice()
    {
        var key = Guid.NewGuid();
        var first = Value<TefReference>(await _counter.RefundAsync(new TefRefundBody(key, _saleId, 0, 18.90m), CancellationToken.None));
        var retry = Value<TefReference>(await _counter.RefundAsync(new TefRefundBody(key, _saleId, 0, 18.90m), CancellationToken.None));

        Assert.StartsWith("SIMEST", first.AcquirerNsu, StringComparison.Ordinal);
        Assert.Equal(first, retry);
    }

    [Fact]
    public async Task OnlyCardAndPix_AreRefundedAtTheAcquirer_UpToWhatWasCaptured()
    {
        Assert.Equal(StatusCodes.Status422UnprocessableEntity,
            StatusOf(await _counter.RefundAsync(new TefRefundBody(Guid.NewGuid(), _saleId, 1, 5m), CancellationToken.None))); // cash
        Assert.Equal(StatusCodes.Status422UnprocessableEntity,
            StatusOf(await _counter.RefundAsync(new TefRefundBody(Guid.NewGuid(), _saleId, 0, 20.01m), CancellationToken.None)));
        Assert.Equal(StatusCodes.Status404NotFound,
            StatusOf(await _counter.RefundAsync(new TefRefundBody(Guid.NewGuid(), _saleId, 7, 1m), CancellationToken.None)));
    }

    [Fact]
    public void TheDevelopmentCertificate_SurvivesItsCallersDisposingWhatTheyGet()
    {
        // Every caller disposes the certificate after signing; a shared instance died after the first NFC-e.
        var source = new DevelopmentCertificate(_fiscal);
        using (source.Certificate())
        {
        }

        using var second = source.Certificate();
        Assert.True(second.HasPrivateKey);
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
