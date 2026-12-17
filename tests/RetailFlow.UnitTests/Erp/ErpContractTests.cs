using System.Net;
using RetailFlow.ErpConnector.Adapters;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Capabilities;
using RetailFlow.ErpIntegration.Ports;
using RetailFlow.ErpIntegration.Strategies;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.UnitTests.Erp;

/// <summary>
/// Contract tests against recorded responses (ADR-0030): each adapter reads its ERP's
/// payload shape and must hand back the canonical model, nothing of the ERP's format.
/// The recordings live next to this file; a customer whose ERP answers differently gets
/// a new recording and a failing test before it gets a wrong price at a till.
/// </summary>
public class ErpContractTests
{
    private static readonly TenantId Client = TenantId.From(Guid.CreateVersion7());

    private static string Recorded(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Erp", "Recorded", name));

    /// <summary>Replays recorded responses by path; records what was asked.</summary>
    private sealed class Replay(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(Uri.UnescapeDataString(request.RequestUri!.PathAndQuery));
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static HttpClient Http(Replay replay) => new(replay) { BaseAddress = new Uri("https://erp.test/sap/opu/odata/sap/") };

    // --- SAP -----------------------------------------------------------------------

    [Fact]
    public async Task Sap_Catalog_ResumesPageByPage_AndMovesTheWatermarkToTheLatestChange()
    {
        var replay = new Replay(r => Json(r.RequestUri!.Query.Contains("$skip=0", StringComparison.Ordinal)
            ? Recorded("sap-products-page1.json") : Recorded("sap-products-page2.json")));
        var sap = new SapAdapter(Http(replay));

        var first = await sap.GetCatalogAsync(null);
        var second = await sap.GetCatalogAsync(first.Watermark);

        Assert.False(first.IsLast);
        Assert.Equal("|2", first.Watermark); // since unknown yet, 2 rows into the cycle
        Assert.True(second.IsLast);
        Assert.Equal("2025-11-15T02:00:00Z|0", second.Watermark); // latest LastChangeDateTime seen
        Assert.Contains("$skip=2", replay.Asked[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sap_Catalog_MapsToTheCanonicalModel()
    {
        var sap = new SapAdapter(Http(new Replay(_ => Json(Recorded("sap-products-page1.json")))));

        var items = (await sap.GetCatalogAsync(null)).Items;

        var coffee = items[0];
        Assert.Equal(("7891000100103", "CAFE TORRADO 500G", "09012100", "UN"), (coffee.ErpCode, coffee.Description, coffee.Ncm, coffee.Unit));
        Assert.Null(coffee.Cest); // empty extension field is absent, not ""
        Assert.Equal(new CanonicalTax(0, "5102", "Taxed", 18m, 0m, 0m, "Standard"), coffee.Tax);
        Assert.Equal(("StAlreadyWithheld", "5405", "Monophasic"), (items[1].Tax!.Icms, items[1].Tax!.Cfop, items[1].Tax!.PisCofins));
    }

    [Fact]
    public async Task Sap_Prices_EndAfterSapsLastValidDay_AndSkipDeletedRecords()
    {
        var sap = new SapAdapter(Http(new Replay(_ => Json(Recorded("sap-prices.json")))));

        var page = await sap.GetPricesAsync(null);
        var prices = page.Items;

        Assert.Equal([12.90m, 9.90m], prices.Select(p => p.UnitPrice)); // the third is ConditionIsDeleted
        Assert.Null(prices[0].ValidTo); // 31.12.9999 in SAP: open-ended
        Assert.Equal(new DateTimeOffset(2025, 11, 24, 0, 0, 0, TimeSpan.Zero), prices[1].ValidTo); // SAP's 23.11 is inclusive: it stops as the 24th begins
        Assert.True(page.IsLast);
    }

    /// <summary>
    /// The validity entity has no LastChangeDateTime (a real S/4HANA 2020 answers 400 to a
    /// filter on it) and also holds taxes, discounts and freight: prices are a snapshot of
    /// the material price conditions only.
    /// </summary>
    [Fact]
    public async Task Sap_Prices_AreASnapshotOfMaterialPriceConditions()
    {
        var replay = new Replay(_ => Json(Recorded("sap-prices.json")));
        var sap = new SapAdapter(Http(replay));

        await sap.GetPricesAsync(null);

        Assert.Equal(SyncMode.FullSnapshot, sap.Capabilities.Pricing);
        var asked = Assert.Single(replay.Asked);
        Assert.DoesNotContain("LastChangeDateTime", asked, StringComparison.Ordinal);
        Assert.Contains("$filter=(ConditionType eq 'PR00' or ConditionType eq 'VKP0') and Material ne ''", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("Customer eq", asked, StringComparison.Ordinal); // a real S/4HANA 2020 answers it with no rows at all
    }

    /// <summary>
    /// Seen in a real S/4HANA 2020: a 53.00 for one customer (VK11 "Cliente/material") beside
    /// the 99.00 list price of the same material. Only the list price is the shelf price.
    /// </summary>
    [Fact]
    public async Task Sap_CustomerAndPriceListRecords_AreNotListPrices()
    {
        const string body = """
            {"d":{"results":[
              {"ConditionRecord":"0000019261","Material":"T-MS102","Customer":"T-S50A02","PriceListType":"","ConditionValidityStartDate":"/Date(1762473600000)/","ConditionValidityEndDate":"/Date(253402214400000)/","to_SlsPrcgConditionRecord":{"ConditionRateValue":"53.00"}},
              {"ConditionRecord":"0000019300","Material":"T-MS102","Customer":"","PriceListType":"01","ConditionValidityStartDate":"/Date(1762473600000)/","ConditionValidityEndDate":"/Date(253402214400000)/","to_SlsPrcgConditionRecord":{"ConditionRateValue":"60.00"}},
              {"ConditionRecord":"0000019348","Material":"T-MS102","Customer":"","PriceListType":"","ConditionValidityStartDate":"/Date(1764720000000)/","ConditionValidityEndDate":"/Date(253402214400000)/","to_SlsPrcgConditionRecord":{"ConditionRateValue":"99.00"}}
            ]}}
            """;
        var sap = new SapAdapter(Http(new Replay(_ => Json(body))));

        var page = await sap.GetPricesAsync(null);

        Assert.Equal(99.00m, Assert.Single(page.Items).UnitPrice);
        Assert.Equal("|3", page.Watermark); // the skipped records still count for the next page
    }

    [Fact]
    public async Task Sap_Prices_AskOnlyForTheTenantsSalesOrganization_AndKeepSapsRecordAsTheKey()
    {
        var replay = new Replay(_ => Json(Recorded("sap-prices.json")));
        var sap = new SapAdapter(Http(replay), new SapPricingScope("1710", "10"));

        var prices = (await sap.GetPricesAsync(null)).Items;

        Assert.Contains("and SalesOrganization eq '1710' and DistributionChannel eq '10'", Assert.Single(replay.Asked), StringComparison.Ordinal);
        Assert.Equal(["0000012345:99991231", "0000012346:20251123"], prices.Select(p => p.ErpKey));
    }

    /// <summary>
    /// The same material, priced in two sales organizations from the same day: two rules.
    /// Keyed by product and start date they collapsed into one, and a real S/4HANA's 10
    /// prices became 8.
    /// </summary>
    [Fact]
    public async Task Sap_TwoPricesStartingTheSameDay_AreTwoRules()
    {
        const string body = """
            {"d":{"results":[
              {"ConditionRecord":"0000000101","Material":"TG11","SalesOrganization":"1010","ConditionValidityStartDate":"/Date(1763164800000)/","ConditionValidityEndDate":"/Date(253402214400000)/","to_SlsPrcgConditionRecord":{"ConditionRateValue":"10.00"}},
              {"ConditionRecord":"0000000102","Material":"TG11","SalesOrganization":"1710","ConditionValidityStartDate":"/Date(1763164800000)/","ConditionValidityEndDate":"/Date(253402214400000)/","to_SlsPrcgConditionRecord":{"ConditionRateValue":"12.00"}}
            ]}}
            """;
        var sap = new SapAdapter(Http(new Replay(_ => Json(body))));

        var prices = (await sap.GetPricesAsync(null)).Items;

        Assert.Equal(2, prices.Select(p => p.ErpKey).Distinct().Count());
        Assert.Equal([10.00m, 12.00m], prices.Select(p => p.UnitPrice));
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, true)]
    [InlineData(HttpStatusCode.Conflict, true)]       // already there: the same sale twice is one sale
    [InlineData(HttpStatusCode.BadRequest, false)]    // refused: a divergence, not a retry
    public async Task Sap_SalePublication_TellsTakenFromRefused(HttpStatusCode status, bool accepted)
    {
        var replay = new Replay(_ => Json("{\"error\":\"material blocked\"}", status));
        var sap = new SapAdapter(Http(replay));

        var verdict = await sap.PublishSaleAsync(Sale());

        Assert.Equal(accepted, verdict.Accepted);
        if (!accepted) Assert.Contains("material blocked", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sap_ServerError_IsTransient_AndThrowsForTheRetry()
    {
        var sap = new SapAdapter(Http(new Replay(_ => Json("{}", HttpStatusCode.ServiceUnavailable))));

        await Assert.ThrowsAsync<HttpRequestException>(() => sap.PublishSaleAsync(Sale()));
    }

    // --- Protheus --------------------------------------------------------------------

    [Fact]
    public async Task Protheus_TrimsPaddedFields_AndShipsPriceInsideTheCatalog()
    {
        var protheus = new ProtheusAdapter(Http(new Replay(_ => Json(Recorded("protheus-products.json")))));

        var page = await protheus.GetCatalogAsync(null);

        var milk = page.Items[0];
        Assert.Equal(("000123", "LEITE INTEGRAL 1L"), (milk.ErpCode, milk.Description));
        Assert.Equal(5.49m, milk.BundledPrice!.UnitPrice);
        Assert.Equal("000123", milk.BundledPrice.ErpCode);
        Assert.Equal("ZeroRate", milk.Tax!.PisCofins);
        Assert.True(page.IsLast);
        Assert.StartsWith("2026-11-14T22:10:00", page.Watermark, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Protheus_Customers_ArePeopleWithAValidCpf_AskedForByField()
    {
        HttpRequestMessage? asked = null;
        var protheus = new ProtheusAdapter(Http(new Replay(r => { asked = r; return Json(Recorded("protheus-customers.json")); })));

        var page = await protheus.GetCustomersAsync(null);

        // A company (J), a CPF with wrong check digits and a nameless record never leave the connector.
        Assert.Equal([("C00010-01", "52998224725", "ANA PEREIRA")], page.Items.Select(c => (c.ErpCode, c.Document, c.Name)));
        Assert.Contains("fields=A1_COD,A1_LOJA,A1_NOME,A1_CGC,A1_PESSOA", asked!.RequestUri!.Query, StringComparison.Ordinal);
        Assert.StartsWith("2026-11-20T09:30:00", page.Watermark, StringComparison.Ordinal);
        Assert.Equal(RetailFlow.ErpIntegration.Capabilities.SyncMode.Delta, protheus.Capabilities.Customers);
    }

    // --- Sankhya ---------------------------------------------------------------------

    [Fact]
    public async Task Sankhya_ReadsTheNewestCatalogFile_AndWritesEachSaleOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rf-sankhya-{Guid.NewGuid():N}");
        var inbound = Directory.CreateDirectory(Path.Combine(root, "in")).FullName;
        var outbound = Path.Combine(root, "out");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Erp", "Recorded", "sankhya-catalogo_20261114.csv"), Path.Combine(inbound, "catalogo_20261114.csv"));
        try
        {
            var sankhya = new SankhyaAdapter(new FolderFileDrop(inbound, outbound));

            var catalog = await sankhya.GetCatalogAsync(null);
            var sale = Sale();
            await sankhya.PublishSaleAsync(sale);
            var again = await sankhya.PublishSaleAsync(sale);

            Assert.Equal(["1001", "1002"], catalog.Items.Select(i => i.ErpCode));
            Assert.Equal(18m, catalog.Items[0].Tax!.IcmsRate);
            Assert.True(again.Accepted);
            Assert.Single(Directory.GetFiles(outbound, "venda_*.csv"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Sankhya_Customers_ComeFromTheNewestFile_PeopleWithAValidCpfOnly()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rf-sankhya-{Guid.NewGuid():N}");
        var inbound = Directory.CreateDirectory(Path.Combine(root, "in")).FullName;
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Erp", "Recorded", "sankhya-clientes_20261120.csv"), Path.Combine(inbound, "clientes_20261120.csv"));
        try
        {
            var sankhya = new SankhyaAdapter(new FolderFileDrop(inbound, Path.Combine(root, "out")));

            var page = await sankhya.GetCustomersAsync(null);

            Assert.Equal([("2001", "11144477735", "MARIA SOUZA")], page.Items.Select(c => (c.ErpCode, c.Document, c.Name)));
            Assert.True(page.IsLast);
            Assert.Equal(RetailFlow.ErpIntegration.Capabilities.SyncMode.FullSnapshot, sankhya.Capabilities.Customers);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Sankhya_PushedPrices_AreDrainedOnce()
    {
        var sankhya = new SankhyaAdapter(new FolderFileDrop("none", "none"));
        sankhya.Receive([new PriceEntry("1001", 14.90m, DateTimeOffset.UtcNow, null)]);

        Assert.Single((await sankhya.GetPricesAsync(null)).Items);
        Assert.Empty((await sankhya.GetPricesAsync(null)).Items);
    }

    [Fact]
    public async Task Sap_Customers_AskOnlyForCodeCpfAndName_AndSkipPartnersWithoutACpf()
    {
        var replay = new Replay(_ => Json(Recorded("sap-business-partners.json")));
        var sap = new SapAdapter(Http(replay));

        var page = await sap.GetCustomersAsync(null);

        Assert.Equal([new CustomerEntry("1000042", "12345678909", "MARIA DA SILVA")], page.Items);
        Assert.Contains("$select=BusinessPartner,BusinessPartnerFullName,LastChangeDate,to_BusinessPartnerTax/BPTaxType,to_BusinessPartnerTax/BPTaxNumber", replay.Asked[0], StringComparison.Ordinal);
        Assert.Contains(new SyncStep(SyncEntity.Customer, SyncMode.Delta), CapabilityResolver.Resolve(sap).Steps);
    }

    // --- the pipeline, end to end on recordings --------------------------------------

    [Fact]
    public async Task ThePipeline_RunsEachDeclaredStep_AndOneFailingStepDoesNotStopTheOthers()
    {
        var replay = new Replay(r => r.RequestUri!.AbsolutePath.Contains("A_Product", StringComparison.Ordinal)
            ? Json(Recorded("sap-products-page2.json"))
            : r.RequestUri.AbsolutePath.Contains("Pricing", StringComparison.OrdinalIgnoreCase)
                ? Json(Recorded("sap-prices.json"))
                : Json("{}", HttpStatusCode.InternalServerError));
        var sap = new SapAdapter(Http(replay));
        var catalog = new Collect<CatalogEntry>();
        var prices = new Collect<PriceEntry>();

        var results = await new PipelineRunner(new Watermarks()).RunAsync(Client, sap, CapabilityResolver.Resolve(sap),
            new ReplicaSinks(catalog, prices, new Collect<StockEntry>(), new Collect<CustomerEntry>()));

        Assert.Single(catalog.Items);
        Assert.Equal(2, prices.Items.Count);
        Assert.NotNull(results.Single(r => r.Step.Entity == SyncEntity.Stock).Error); // stock failed, the rest went through
    }

    /// <summary>
    /// The SAP price snapshot timed out (HttpClient's 30 s) and took the whole connector down:
    /// a timeout surfaces as a cancellation. It is the step's failure, not a shutdown.
    /// </summary>
    [Fact]
    public async Task AnErpThatTimesOut_FailsThatStep_AndTheOthersStillRun()
    {
        var replay = new Replay(r => r.RequestUri!.AbsolutePath.Contains("Pricing", StringComparison.OrdinalIgnoreCase)
            ? throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 30 seconds elapsing.", new TimeoutException())
            : r.RequestUri.AbsolutePath.Contains("A_Product", StringComparison.Ordinal)
                ? Json(Recorded("sap-products-page2.json"))
                : Json("{\"d\":{\"results\":[]}}"));
        var sap = new SapAdapter(Http(replay));
        var catalog = new Collect<CatalogEntry>();

        var results = await new PipelineRunner(new Watermarks()).RunAsync(Client, sap, CapabilityResolver.Resolve(sap),
            new ReplicaSinks(catalog, new Collect<PriceEntry>(), new Collect<StockEntry>(), new Collect<CustomerEntry>()));

        Assert.IsType<TaskCanceledException>(results.Single(r => r.Step.Entity == SyncEntity.Price).Error);
        Assert.Single(catalog.Items);
        Assert.Contains(results, r => r.Step.Entity == SyncEntity.Customer); // the steps after it still ran
    }

    private static CanonicalSale Sale() => new(Guid.CreateVersion7(), "STORE-42", new DateOnly(2026, 11, 14), "003", 1457, 12.90m,
        [new CanonicalSale.Line(1, "7891000100103", 1, 12.90m, 0m, 12.90m)], [new CanonicalSale.Tender("cash", 20m)]);

    private sealed class Collect<T> : IReplicaSink<T>
    {
        public List<T> Items { get; } = [];

        public Task UpsertAsync(TenantId client, IReadOnlyList<T> items, CancellationToken cancellationToken = default)
        {
            Items.AddRange(items);
            return Task.CompletedTask;
        }

        public Task BeginSnapshotAsync(TenantId client, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CompleteSnapshotAsync(TenantId client, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Watermarks : IWatermarkStore
    {
        private readonly Dictionary<SyncEntity, string> _values = [];

        public Task<string?> GetAsync(TenantId client, SyncEntity entity, CancellationToken cancellationToken = default) =>
            Task.FromResult(_values.TryGetValue(entity, out var v) ? v : null);

        public Task SaveAsync(TenantId client, SyncEntity entity, string watermark, CancellationToken cancellationToken = default)
        {
            _values[entity] = watermark;
            return Task.CompletedTask;
        }
    }
}
