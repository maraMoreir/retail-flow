using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Capabilities;
using RetailFlow.ErpIntegration.Ports;

namespace RetailFlow.ErpConnector.Adapters;

/// <summary>
/// TOTVS Protheus over REST (C4: "Protheus · REST / SOAP"). Protheus REST services are
/// the customer's own (TLPP/ADVPL), so this adapter speaks the contract the connector
/// publishes for them: paged JSON with <c>hasNext</c>.
///
/// Price arrives inside the catalog payload - so there is no IPriceProvider, and the
/// price travels as the catalog entry's bundled price. Stock only by full load. Customers
/// (SA1) by delta: people only (A1_PESSOA = F) with a CPF, and only the fields the store
/// needs - asked for by name, so the rest of the record does not cross the wire (ADR-0027).
/// Watermark: "since|page".
/// </summary>
internal sealed class ProtheusAdapter(HttpClient http) : IErpAdapter, ICatalogProvider, IStockProvider, ICustomerProvider, ISalesPublisher
{
    public const int PageSize = 200;

    public string Name => "Protheus";

    public ErpCapabilities Capabilities { get; } = new()
    {
        Catalog = SyncMode.Delta,
        PricingBundledWithCatalog = true,
        Stock = SyncMode.FullSnapshot,
        Customers = SyncMode.Delta,
        PublishesSales = true,
    };

    public async Task<Page<CatalogEntry>> GetCatalogAsync(string? watermark, CancellationToken cancellationToken = default)
    {
        var (since, page) = Position(watermark);
        var url = $"api/retailflow/v1/products?page={page}&pageSize={PageSize}" + (since is null ? string.Empty : $"&since={Uri.EscapeDataString(since)}");
        using var doc = await GetAsync(url, cancellationToken);
        var root = doc.RootElement;

        var items = root.GetProperty("items").EnumerateArray().Select(p =>
        {
            var code = p.GetProperty("B1_COD").GetString()!.Trim();
            var tax = p.TryGetProperty("tax", out var t)
                ? new CanonicalTax(t.GetProperty("origem").GetInt32(), t.GetProperty("cfop").GetString()!, t.GetProperty("cstIcms").GetString()!,
                    t.GetProperty("aliqIcms").GetDecimal(), t.TryGetProperty("aliqFcp", out var f) ? f.GetDecimal() : 0m,
                    t.TryGetProperty("redBcIcms", out var red) ? red.GetDecimal() : 0m,
                    t.TryGetProperty("pisCofins", out var pc) ? pc.GetString()! : "Standard")
                : null;
            var price = p.TryGetProperty("DA1_PRCVEN", out var v)
                ? new PriceEntry(code, v.GetDecimal(), DateTimeOffset.Parse(p.GetProperty("DA1_DATVIG").GetString()!, CultureInfo.InvariantCulture), null)
                : null;
            return new CatalogEntry(code, p.GetProperty("B1_DESC").GetString()!.Trim(), Optional(p, "B1_CODBAR"), Optional(p, "B1_POSIPI"),
                Optional(p, "B1_UM") ?? "UN", Optional(p, "B1_CEST"), tax, price);
        }).ToList();

        var more = root.GetProperty("hasNext").GetBoolean();
        var latest = root.TryGetProperty("lastChange", out var lc) ? lc.GetString() : since;
        return new Page<CatalogEntry>(items, more ? $"{since}|{page + 1}" : $"{latest}|1", !more);
    }

    public async Task<Page<StockEntry>> GetStockAsync(string? watermark, CancellationToken cancellationToken = default)
    {
        var (_, page) = Position(watermark);
        using var doc = await GetAsync($"api/retailflow/v1/stock?page={page}&pageSize={PageSize}", cancellationToken);
        var root = doc.RootElement;
        var items = root.GetProperty("items").EnumerateArray()
            .Select(s => new StockEntry(s.GetProperty("B2_COD").GetString()!.Trim(), s.GetProperty("B2_FILIAL").GetString()!, s.GetProperty("B2_QATU").GetDecimal()))
            .ToList();
        var more = root.GetProperty("hasNext").GetBoolean();
        return new Page<StockEntry>(items, $"|{page + 1}", !more);
    }

    public async Task<Page<CustomerEntry>> GetCustomersAsync(string? watermark, CancellationToken cancellationToken = default)
    {
        var (since, page) = Position(watermark);
        var url = $"api/retailflow/v1/customers?page={page}&pageSize={PageSize}&fields=A1_COD,A1_LOJA,A1_NOME,A1_CGC,A1_PESSOA" +
                  (since is null ? string.Empty : $"&since={Uri.EscapeDataString(since)}");
        using var doc = await GetAsync(url, cancellationToken);
        var root = doc.RootElement;

        var items = root.GetProperty("items").EnumerateArray()
            .Where(c => Optional(c, "A1_PESSOA") == "F")
            .Select(c => (Code: $"{Optional(c, "A1_COD")}-{Optional(c, "A1_LOJA") ?? "01"}", Name: Optional(c, "A1_NOME"), Cpf: CustomerDocuments.Cpf(Optional(c, "A1_CGC"))))
            .Where(c => c.Cpf is not null && c.Name is not null)
            .Select(c => new CustomerEntry(c.Code, c.Cpf!, c.Name!))
            .ToList();

        var more = root.GetProperty("hasNext").GetBoolean();
        var latest = root.TryGetProperty("lastChange", out var lc) ? lc.GetString() : since;
        return new Page<CustomerEntry>(items, more ? $"{since}|{page + 1}" : $"{latest}|1", !more);
    }

    public async Task<SalePublication> PublishSaleAsync(CanonicalSale sale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sale);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("api/retailflow/v1/sales", UriKind.Relative)) { Content = JsonContent.Create(sale) };
        request.Headers.Add("Idempotency-Key", sale.SaleId.ToString());
        using var response = await http.SendAsync(request, cancellationToken);
        return await SapAdapter.Verdict(response, cancellationToken);
    }

    private async Task<JsonDocument> GetAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(url, UriKind.Relative), cancellationToken);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private static (string? Since, int Page) Position(string? watermark)
    {
        if (string.IsNullOrEmpty(watermark)) return (null, 1);
        var parts = watermark.Split('|');
        return (string.IsNullOrEmpty(parts[0]) ? null : parts[0], parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 1);
    }

    private static string? Optional(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString()!.Trim() is { Length: > 0 } s ? s : null;
}
