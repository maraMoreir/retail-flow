using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Capabilities;
using RetailFlow.ErpIntegration.Ports;

namespace RetailFlow.ErpConnector.Adapters;

/// <summary>
/// SAP S/4HANA over OData v2 (C4: "SAP · REST / IDoc"): catalog, stock and customers by
/// delta, prices by full snapshot.
///
/// Read side: A_Product with its descriptions, filtered by LastChangeDateTime, and the
/// sales pricing condition records, which have no change timestamp. Brazilian fiscal fields (NCM, CEST, the tax matrix)
/// live in each customer's extension fields (YY1_*) - the names below are the ones this
/// connector's contract asks the customer to expose, validated per customer in
/// homologação. Write side: the customer's sales inbound service (IDoc or API), behind
/// one POST, idempotent by the sale id.
///
/// Watermark: "since|skip" - the change instant the cycle started from and how far into
/// it the last saved page got, so a cycle that dies on page 40 resumes on page 41.
/// </summary>
/// <summary>The sales organization and distribution channel a tenant's stores sell through.</summary>
internal sealed record SapPricingScope(string SalesOrganization, string? DistributionChannel);

internal sealed class SapAdapter(HttpClient http, SapPricingScope? pricing = null) : IErpAdapter, ICatalogProvider, IPriceProvider, IStockProvider, ICustomerProvider, ISalesPublisher, ISalesRegistry
{
    public const int PageSize = 500;

    public string Name => "SAP";

    public ErpCapabilities Capabilities { get; } = new()
    {
        Catalog = SyncMode.Delta,
        Pricing = SyncMode.FullSnapshot,
        Stock = SyncMode.Delta,
        Customers = SyncMode.Delta,
        PublishesSales = true,
    };

    public async Task<Page<CatalogEntry>> GetCatalogAsync(string? watermark, CancellationToken cancellationToken = default)
    {
        var (since, skip) = Position(watermark);
        var url = $"API_PRODUCT_SRV/A_Product?$format=json&$expand=to_Description&$orderby=LastChangeDateTime&$top={PageSize}&$skip={skip}" +
                  (since is null ? string.Empty : $"&$filter=LastChangeDateTime gt datetimeoffset'{since}'");
        var (rows, more) = await ODataAsync(url, cancellationToken);

        var items = rows.Select(r => new CatalogEntry(
            r.GetProperty("Product").GetString()!,
            Description(r),
            Text(r, "ProductStandardID"),
            Text(r, "YY1_NCM_PRD"),
            Text(r, "BaseUnit") ?? "UN",
            Text(r, "YY1_CEST_PRD"),
            Text(r, "YY1_ICMS_CST_PRD") is { } cst
                ? new CanonicalTax(int.Parse(Text(r, "YY1_ORIGEM_PRD") ?? "0", CultureInfo.InvariantCulture), Text(r, "YY1_CFOP_PRD") ?? "5102",
                    cst, Decimal(r, "YY1_ICMS_ALIQ_PRD"), Decimal(r, "YY1_FCP_ALIQ_PRD"), Decimal(r, "YY1_ICMS_RED_PRD"), Text(r, "YY1_PISCOFINS_PRD") ?? "Standard")
                : null)).ToList();

        return Next(items, rows, since, skip, more, "LastChangeDateTime");
    }

    /// <summary>
    /// Sales prices are a full snapshot: the standard pricing API carries no change
    /// timestamp (only the record's CreationDate, which a price change does not touch), as a
    /// real S/4HANA 2020 showed. Only material prices are asked for - PR00, and VKP0 where
    /// SAP Retail is active - since the same entity also holds taxes (MWST), discounts and
    /// freight. A deleted record is skipped.
    ///
    /// Only list prices: the records with no customer and no price list. The same condition
    /// type also holds prices negotiated with one customer (VK11 "Cliente/material") - a
    /// real S/4HANA had one, cheaper than the list price; read as a list price, every
    /// consumer at the till would have paid it, since the till charges the lower of two
    /// valid prices (Lei 10.962).
    ///
    /// A price belongs to a sales organization and distribution channel, and a tenant's
    /// stores sell through one of each: with a <see cref="SapPricingScope"/> only those are
    /// asked for. Each price keeps SAP's ConditionRecord as its key, so two prices for the
    /// same material starting the same day are two rules, never one overwriting the other.
    /// </summary>
    public async Task<Page<PriceEntry>> GetPricesAsync(string? watermark, CancellationToken cancellationToken = default)
    {
        var (_, skip) = Position(watermark);
        var scope = pricing is { } p
            ? $" and SalesOrganization eq '{p.SalesOrganization}'" + (p.DistributionChannel is { Length: > 0 } dc ? $" and DistributionChannel eq '{dc}'" : string.Empty)
            : string.Empty;
        var url = $"API_SLSPRICINGCONDITIONRECORD_SRV/A_SlsPrcgCndnRecdValidity?$format=json&$expand=to_SlsPrcgConditionRecord" +
                  $"&$filter=(ConditionType eq 'PR00' or ConditionType eq 'VKP0') and Material ne ''{scope}" +
                  $"&$orderby=ConditionRecord&$top={PageSize}&$skip={skip}";
        var (rows, more) = await ODataAsync(url, cancellationToken);

        var items = rows
            .Where(r => !(r.GetProperty("to_SlsPrcgConditionRecord").TryGetProperty("ConditionIsDeleted", out var deleted) && deleted.ValueKind == JsonValueKind.True))
            // Filtered here, not in $filter: a real S/4HANA 2020 answers "Customer eq ''"
            // with no rows at all, list prices included.
            .Where(r => Text(r, "Customer") is null && Text(r, "PriceListType") is null)
            .Select(r => new PriceEntry(
                r.GetProperty("Material").GetString()!,
                decimal.Parse(r.GetProperty("to_SlsPrcgConditionRecord").GetProperty("ConditionRateValue").GetString()!, CultureInfo.InvariantCulture),
                ODataDate(r.GetProperty("ConditionValidityStartDate").GetString()!),
                // SAP's end date is inclusive (valid the whole day); a rule's ValidTo is the
                // instant it stops - the start of the next day.
                r.TryGetProperty("ConditionValidityEndDate", out var end) && end.GetString() is { } e && ODataDate(e).Year < 9999 ? ODataDate(e).AddDays(1) : null,
                Key(r))).ToList();

        return new Page<PriceEntry>(items, $"|{skip + rows.Count}", !more);
    }

    public async Task<Page<StockEntry>> GetStockAsync(string? watermark, CancellationToken cancellationToken = default)
    {
        var (since, skip) = Position(watermark);
        var url = $"API_MATERIAL_STOCK_SRV/A_MatlStkInAcctMod?$format=json&$top={PageSize}&$skip={skip}";
        var (rows, more) = await ODataAsync(url, cancellationToken);
        var items = rows.Select(r => new StockEntry(
            r.GetProperty("Material").GetString()!, r.GetProperty("Plant").GetString()!,
            decimal.Parse(r.GetProperty("MatlWrhsStkQtyInMatlBaseUnit").GetString()!, CultureInfo.InvariantCulture))).ToList();
        return new Page<StockEntry>(items, more ? $"{since}|{skip + rows.Count}" : $"{since}|0", !more);
    }

    /// <summary>
    /// Business partners that are people (category 1) with a CPF (tax type BR2). Only the
    /// code, the CPF and the name are read - $select asks SAP for nothing more, so the rest
    /// of the record does not even cross the wire (ADR-0027).
    /// </summary>
    public async Task<Page<CustomerEntry>> GetCustomersAsync(string? watermark, CancellationToken cancellationToken = default)
    {
        var (since, skip) = Position(watermark);
        var url = $"API_BUSINESS_PARTNER/A_BusinessPartner?$format=json&$select=BusinessPartner,BusinessPartnerFullName,LastChangeDate,to_BusinessPartnerTax/BPTaxType,to_BusinessPartnerTax/BPTaxNumber" +
                  $"&$expand=to_BusinessPartnerTax&$orderby=LastChangeDate&$top={PageSize}&$skip={skip}&$filter=BusinessPartnerCategory eq '1'" +
                  (since is null ? string.Empty : $" and LastChangeDate ge datetime'{since[..10]}T00:00:00'");
        var (rows, more) = await ODataAsync(url, cancellationToken);

        var items = rows
            .Select(r => (Code: r.GetProperty("BusinessPartner").GetString()!, Name: Text(r, "BusinessPartnerFullName"), Cpf: Cpf(r)))
            .Where(c => c.Cpf is not null && c.Name is not null)
            .Select(c => new CustomerEntry(c.Code, c.Cpf!, c.Name!)).ToList();
        return Next(items, rows, since, skip, more, "LastChangeDate");
    }

    public async Task<SalePublication> PublishSaleAsync(CanonicalSale sale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sale);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("ZRETAILFLOW_SALES_SRV/Sales", UriKind.Relative))
        {
            Content = JsonContent.Create(sale),
        };
        request.Headers.Add("Idempotency-Key", sale.SaleId.ToString());
        using var response = await http.SendAsync(request, cancellationToken);
        return await Verdict(response, cancellationToken);
    }

    public async Task<IReadOnlyList<Guid>> RegisteredSalesAsync(DateOnly businessDate, CancellationToken cancellationToken = default)
    {
        var (rows, _) = await ODataAsync($"ZRETAILFLOW_SALES_SRV/Sales?$format=json&$select=SaleId&$filter=BusinessDate eq datetime'{businessDate:yyyy-MM-dd}T00:00:00'", cancellationToken);
        return [.. rows.Select(r => Guid.Parse(r.GetProperty("SaleId").GetString()!))];
    }

    /// <summary>201/200: taken. 409: already there - the same sale twice is one sale. Other 4xx: refused, a divergence.</summary>
    internal static async Task<SalePublication> Verdict(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return SalePublication.Ok(response.Headers.Location?.ToString());
        if (response.StatusCode == HttpStatusCode.Conflict) return SalePublication.Ok(null);
        if ((int)response.StatusCode is >= 400 and < 500)
        {
            return SalePublication.Refused($"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(cancellationToken)}");
        }

        response.EnsureSuccessStatusCode(); // 5xx: transient, let the message retry
        return SalePublication.Refused("unreachable");
    }

    private async Task<(List<JsonElement> Rows, bool More)> ODataAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(new Uri(url, UriKind.Relative), cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // SAP says why in the body (error.message.value): without it a 400 is a guess.
            throw new HttpRequestException(
                $"SAP answered {(int)response.StatusCode} for {url.Split('?')[0]}: {ErrorOf(await response.Content.ReadAsStringAsync(cancellationToken))}",
                null, response.StatusCode);
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var d = doc.RootElement.GetProperty("d");
        var rows = d.GetProperty("results").EnumerateArray().Select(e => e.Clone()).ToList();
        return (rows, d.TryGetProperty("__next", out _));
    }

    /// <summary>
    /// SAP's id for one validity of a price: the condition record plus where its validity
    /// ends, which is the entity's own key - a record can be re-dated into several validities.
    /// </summary>
    private static string Key(JsonElement r) =>
        $"{r.GetProperty("ConditionRecord").GetString()}:{ODataDate(r.GetProperty("ConditionValidityEndDate").GetString()!).UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}";

    /// <summary>The OData v2 error message, or the start of whatever came back (an HTML page from the ICM).</summary>
    internal static string ErrorOf(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("message", out var message)
                && message.TryGetProperty("value", out var value))
            {
                return value.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // not JSON: XML error or an HTML page
        }

        return body.Length > 300 ? body[..300] : body;
    }

    private static Page<T> Next<T>(List<T> items, List<JsonElement> rows, string? since, int skip, bool more, string changeField)
    {
        if (more) return new Page<T>(items, $"{since}|{skip + rows.Count}", false);

        // Last page: the next cycle starts after the latest change seen in this one.
        var latest = rows.Select(r => r.TryGetProperty(changeField, out var c) && c.GetString() is { } s ? ODataDate(s) : (DateTimeOffset?)null).Max();
        var newSince = latest?.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) ?? since;
        return new Page<T>(items, $"{newSince}|0", true);
    }

    private static (string? Since, int Skip) Position(string? watermark)
    {
        if (string.IsNullOrEmpty(watermark)) return (null, 0);
        var parts = watermark.Split('|');
        return (string.IsNullOrEmpty(parts[0]) ? null : parts[0], parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0);
    }

    /// <summary>OData v2 dates: "/Date(1731628800000)/" or "/Date(1731628800000+0000)/".</summary>
    internal static DateTimeOffset ODataDate(string value)
    {
        var digits = new string(value.SkipWhile(c => !char.IsAsciiDigit(c) && c != '-').TakeWhile(c => char.IsAsciiDigit(c) || c == '-').ToArray());
        return DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(digits, CultureInfo.InvariantCulture));
    }

    private static string Description(JsonElement r) =>
        r.TryGetProperty("to_Description", out var d) && d.TryGetProperty("results", out var list)
            ? list.EnumerateArray().Where(x => x.GetProperty("Language").GetString() is "PT" or "pt").Select(x => x.GetProperty("ProductDescription").GetString()).FirstOrDefault()
              ?? list.EnumerateArray().Select(x => x.GetProperty("ProductDescription").GetString()).FirstOrDefault() ?? string.Empty
            : string.Empty;

    private static string? Cpf(JsonElement r) =>
        r.TryGetProperty("to_BusinessPartnerTax", out var t) && t.TryGetProperty("results", out var list)
            ? list.EnumerateArray().Where(x => x.GetProperty("BPTaxType").GetString() == "BR2")
                .Select(x => new string((x.GetProperty("BPTaxNumber").GetString() ?? string.Empty).Where(char.IsAsciiDigit).ToArray()))
                .FirstOrDefault(d => d.Length == 11)
            : null;

    private static string? Text(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static decimal Decimal(JsonElement r, string name) =>
        Text(r, name) is { } s ? decimal.Parse(s, CultureInfo.InvariantCulture) : 0m;
}
