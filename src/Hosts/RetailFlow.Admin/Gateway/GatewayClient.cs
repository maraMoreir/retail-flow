using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace RetailFlow.Admin.Gateway;

public sealed record DeviceRow(
    Guid Id, Guid Store, string Status, string Ring, string? Version, string UpdateStatus, DateTimeOffset? LastSeen,
    string? CertificateThumbprint, DateTimeOffset? CertificateNotAfter, string? CertificateStage, bool Silent, IReadOnlyList<string> Alerts);

/// <summary>Someone who may work a till (ADR-0038): from Keycloak, with whether the till PIN is set.</summary>
public sealed record OperatorRow(Guid Id, string Username, string Name, string? Matricula, IReadOnlyList<string> Roles, bool HasPin, DateTimeOffset? PinUpdatedAt);

/// <summary>A return's card or Pix refund the acquirer did not confirm at the counter: the customer is still owed it.</summary>
public sealed record OwedRefundRow(Guid TransactionId, DateOnly BusinessDate, Guid ReturnId, Guid? StoreId, Guid? SaleId, string Method, decimal Amount, DateTimeOffset RecordedAt);

/// <summary>A card charge no sale took that the store could not give back by itself (ADR-0016).</summary>
public sealed record OwedReversalRow(
    Guid DeviceId, Guid StoreId, string ConcentratorId, string AcquirerNsu, string? AuthorizationCode, string Method, decimal Amount,
    DateTimeOffset AuthorizedAt, string? Problem, DateTimeOffset FirstReportedAt, DateTimeOffset DueAt);

/// <summary>A sale whose NFC-e was cancelled and that still counts until it is returned (ADR-0016, step 5).</summary>
public sealed record CancelledReceiptRow(
    Guid SaleId, Guid StoreId, DateOnly BusinessDate, string AccessKey, DateTimeOffset CancelledAt, string CancelledBy, string Reason,
    bool SaleArrived, decimal Sold, decimal Returned);

public sealed record DivergenceRow(Guid Id, string Kind, string Reference, string Detail, string Owner, DateTimeOffset DueAt);

public sealed record CatalogProductRow(
    string Code, string Description, string? Gtin, string Unit, string? Ncm, bool HasTax, string Source, bool Active,
    decimal? Price, int ValidPrices, DateTimeOffset UpdatedAt);

public sealed record CatalogPage(
    int Total, int Active, int Priced, int WithTax, int Matching, int Page, int PageSize, IReadOnlyList<CatalogProductRow> Products)
{
    public int Pages => Math.Max(1, (int)Math.Ceiling(Matching / (double)PageSize));
}

/// <summary>The catalog's column filters; empty means "any".</summary>
public sealed record CatalogFilter
{
    public string? Product { get; set; }
    public string? Gtin { get; set; }
    public string? Unit { get; set; }
    public string? Ncm { get; set; }
    public decimal? PriceMin { get; set; }
    public decimal? PriceMax { get; set; }
    public string? Situation { get; set; }

    public bool IsEmpty => this == new CatalogFilter();
}

public sealed record EnrollmentToken(string Token, DateTimeOffset ExpiresAt);

public sealed record StoreRow(
    Guid Id, string Code, string Name, string Document, string StateCode, string TimeZone, string DayStart, bool Active, bool Pilot,
    int Devices, DateTimeOffset? LastSeen);

public sealed record ErpCapabilitiesView(string Catalog, string Pricing, bool PricingBundledWithCatalog, string Stock, string Customers, bool PublishesSales);

public sealed record ErpStepView(string Entity, string Mode);

public sealed record ErpWatermarkView(string Entity, string Watermark, DateTimeOffset UpdatedAt);

public sealed record ErpStepReport(string Entity, string Mode, DateTimeOffset At, int? Items, int? Pages, string? Error);

public sealed record ErpIntegrationView(
    bool Configured, string? Adapter, ErpCapabilitiesView? Capabilities, IReadOnlyList<ErpStepView>? Steps,
    IReadOnlyList<ErpWatermarkView>? Watermarks, IReadOnlyDictionary<string, long>? Mappings, IReadOnlyList<ErpStepReport>? LastRun,
    bool Running, int PublishedToday, string? DivergenceOwner);

public sealed record ErpMappingRow(string Entity, string ErpCode, Guid InternalId, DateTimeOffset CreatedAt);

public sealed record ErpMappingPage(int Page, int PageSize, int Total, IReadOnlyList<ErpMappingRow> Items);

public sealed record DayFindingRow(string Kind, Guid SaleId, decimal? StoreTotal, decimal? CloudTotal);

public sealed record DayAuditRow(
    Guid StoreId, DateOnly BusinessDate, string Status, int StoreCount, decimal StoreTotal, int CloudCount, decimal CloudTotal,
    IReadOnlyList<DayFindingRow> Findings, DateTimeOffset AuditedAt);

public sealed record EdgeHealthRow(
    int Level, long OutboxPending, DateTimeOffset? OldestPendingAt, int SalesLastHour, double? SaleCloseP95Seconds, int ContingencyLastHour,
    DateTimeOffset? PriceAppliedAt);

public sealed record DeviceHealthRow(Guid DeviceId, string? Version, DateTimeOffset? LastSeen, DateTimeOffset? ReportedAt, EdgeHealthRow? Health);

public sealed record StoreHealthRow(Guid StoreId, string? Code, string? Name, bool Pilot, IReadOnlyList<DeviceHealthRow> Devices);

public sealed record StoreDirectory(IReadOnlyList<StoreRow> Stores, IReadOnlyList<Guid> Unregistered);

/// <summary>The store form; everything a string so the screen can hold what the person typed.</summary>
public sealed class StoreForm
{
    public Guid Id { get; set; }
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Document { get; set; } = string.Empty;
    public string StateCode { get; set; } = "SP";
    public string TimeZone { get; set; } = "America/Sao_Paulo";
    public string DayStart { get; set; } = "06:00";
    public bool Active { get; set; } = true;
    public bool Pilot { get; set; }

    public static StoreForm From(StoreRow s) => new()
    {
        Id = s.Id, Code = s.Code, Name = s.Name, Document = s.Document, StateCode = s.StateCode,
        TimeZone = s.TimeZone, DayStart = s.DayStart, Active = s.Active, Pilot = s.Pilot,
    };
}

public sealed record FiscalDocumentRow(
    Guid Id, DateOnly BusinessDate, DateTimeOffset CreatedAt, Guid StoreId, int Model, int Series, long Number, string? AccessKey,
    string ReferenceKind, string Status, string? SefazStatus, string? SefazReason, string? Protocol, string? XmlUri,
    DateTimeOffset? CancelledAt, string? CancelProtocol, string? CancelReason);

public sealed record FiscalDocumentPage(int Total, IReadOnlyList<FiscalDocumentRow> Items);

public sealed record DanfeParty(string Document, string Name, string? StateRegistration, string? Address);

public sealed record DanfeItem(int Number, string Code, string Description, string Ncm, string Cfop, string Unit,
    decimal Quantity, decimal UnitPrice, decimal Total, decimal Discount);

public sealed record DanfeTotals(decimal Products, decimal Discount, decimal Total, decimal Icms, decimal IcmsSt,
    decimal Pis, decimal Cofins, decimal ApproximateTaxes, decimal? Ibs, decimal? Cbs);

public sealed record DanfePayment(string Code, string Description, decimal Amount);

public sealed record DanfeView(
    int Model, string AccessKey, string FormattedKey, int Series, long Number, DateTimeOffset IssuedAt, bool IsHomologation, bool IssuedInContingency,
    string NatureOfOperation, DanfeParty Emitter, DanfeParty? Recipient,
    IReadOnlyList<DanfeItem> Items, DanfeTotals Totals, IReadOnlyList<DanfePayment> Payments, decimal Change,
    string? Protocol, DateTimeOffset? AuthorizedAt, string? QrCode, string? ConsultationUrl,
    IReadOnlyList<string> References, string? AdditionalInfo);

public sealed record FiscalDocumentDetail(
    FiscalDocumentRow Document, DanfeView? Danfe, string? DanfeError, DateTimeOffset? CancellableUntil, string? CannotCancel);

public sealed record InutilizationRow(
    Guid Id, DateTimeOffset CreatedAt, string Cnpj, int StateCode, int Model, int Series, long First, long Last, string Reason,
    string Protocol, string XmlUri, string RequestedBy);

public sealed record InutilizationPage(int Total, IReadOnlyList<InutilizationRow> Items);

public sealed record FiscalActionResult(string? Protocol, string? Message);

public sealed class InutilizationForm
{
    public Guid Store { get; set; }
    public int Model { get; set; } = 65;
    public int Series { get; set; } = 1;
    public long? First { get; set; }
    public long? Last { get; set; }
    public string Reason { get; set; } = string.Empty;
}

/// <summary>A refusal the screen can explain: the API's problem title.</summary>
public sealed class GatewayRefusalException(string code, string? detail) : Exception(detail ?? code)
{
    public string Code { get; } = code;
}

/// <summary>
/// Everything the Admin reads or changes, through the API Gateway like any other client
/// (C4: the Admin references no module and opens no database).
/// </summary>
public sealed class GatewayClient(HttpClient http, AdminSettings settings)
{
    public async Task<IReadOnlyList<DeviceRow>> DevicesAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<DeviceRow>>("api/admin/v1/devices", ct) ?? [];

    public async Task<EnrollmentToken> EnrollmentTokenAsync(Guid store, CancellationToken ct = default)
    {
        using var response = await http.PostAsync(new Uri($"api/admin/v1/stores/{store}/enrollment-tokens", UriKind.Relative), null, ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<EnrollmentToken>(ct))!;
    }

    public async Task RevokeAsync(Guid device, CancellationToken ct = default)
    {
        using var response = await http.PostAsync(new Uri($"api/admin/v1/devices/{device}/revoke", UriKind.Relative), null, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task<CatalogPage> CatalogAsync(CatalogFilter? filter = null, int page = 1, int pageSize = 15, CancellationToken ct = default)
    {
        var f = filter ?? new CatalogFilter();
        var query = new List<string> { $"page={page}", $"pageSize={pageSize}" };
        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) query.Add($"{name}={Uri.EscapeDataString(value.Trim())}");
        }

        Add("product", f.Product);
        Add("gtin", f.Gtin);
        Add("unit", f.Unit);
        Add("ncm", f.Ncm);
        Add("priceMin", f.PriceMin?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("priceMax", f.PriceMax?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("situation", f.Situation);

        return await http.GetFromJsonAsync<CatalogPage>($"api/admin/v1/catalog/products?{string.Join('&', query)}", ct)
            ?? new CatalogPage(0, 0, 0, 0, 0, 1, pageSize, []);
    }

    public async Task<StoreDirectory> StoresAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<StoreDirectory>("api/admin/v1/stores", ct) ?? new StoreDirectory([], []);

    public async Task SaveStoreAsync(StoreForm store, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        using var response = await http.PutAsJsonAsync($"api/admin/v1/stores/{store.Id}", new
        {
            store.Code, store.Name, store.Document, store.StateCode, store.TimeZone, store.DayStart, store.Active, store.Pilot,
        }, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict)
        {
            var problem = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            throw new GatewayRefusalException(
                problem.TryGetProperty("title", out var t) ? t.GetString() ?? "erro" : "erro",
                problem.TryGetProperty("detail", out var d) ? d.GetString() : null);
        }

        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<DayAuditRow>> DayAuditsAsync(DateOnly from, string? status, CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<DayAuditRow>>(
            $"api/admin/v1/day-audits?from={from:yyyy-MM-dd}&status={Uri.EscapeDataString(status ?? "")}", ct) ?? [];

    public async Task<IReadOnlyList<StoreHealthRow>> NetworkHealthAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<StoreHealthRow>>("api/admin/v1/network-health", ct) ?? [];

    public async Task<ErpIntegrationView> IntegrationAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<ErpIntegrationView>($"erp/v1/integration?tenant={settings.TenantId}", ct)
        ?? new ErpIntegrationView(false, null, null, null, null, null, null, false, 0, null);

    public async Task<ErpMappingPage> MappingsAsync(string? entity, string? search, int page, int pageSize, CancellationToken ct = default) =>
        await http.GetFromJsonAsync<ErpMappingPage>(
            $"erp/v1/integration/mappings?tenant={settings.TenantId}&entity={Uri.EscapeDataString(entity ?? "")}&q={Uri.EscapeDataString(search ?? "")}&page={page}&pageSize={pageSize}", ct)
        ?? new ErpMappingPage(page, pageSize, 0, []);

    /// <summary>Runs one sync cycle now; false when one is already running.</summary>
    public async Task<bool> RunCycleAsync(CancellationToken ct = default)
    {
        using var response = await http.PostAsync(new Uri($"erp/v1/integration/cycle?tenant={settings.TenantId}", UriKind.Relative), null, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Conflict) return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public async Task<FiscalDocumentPage> FiscalDocumentsAsync(string? search, string? status, int page, int pageSize, CancellationToken ct = default) =>
        await http.GetFromJsonAsync<FiscalDocumentPage>(
            $"fiscal/admin/v1/documents?search={Uri.EscapeDataString(search ?? "")}&status={Uri.EscapeDataString(status ?? "")}&page={page}&pageSize={pageSize}", ct)
        ?? new FiscalDocumentPage(0, []);

    public async Task<FiscalDocumentDetail?> FiscalDocumentAsync(Guid id, CancellationToken ct = default) =>
        await http.GetFromJsonAsync<FiscalDocumentDetail>($"fiscal/admin/v1/documents/{id}", ct);

    /// <summary>Cancels at SEFAZ; a refusal (window, reason, SEFAZ said no, SEFAZ unreachable) comes back as <see cref="GatewayRefusalException"/>.</summary>
    public async Task<FiscalActionResult> CancelFiscalDocumentAsync(Guid id, string reason, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync($"fiscal/admin/v1/documents/{id}/cancellation", new { reason }, ct);
        await ThrowIfRefusedAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<FiscalActionResult>(ct) ?? new FiscalActionResult(null, null);
    }

    public async Task<InutilizationPage> InutilizationsAsync(int page, int pageSize, CancellationToken ct = default) =>
        await http.GetFromJsonAsync<InutilizationPage>($"fiscal/admin/v1/inutilizations?page={page}&pageSize={pageSize}", ct)
        ?? new InutilizationPage(0, []);

    public async Task<FiscalActionResult> InutilizeAsync(StoreRow store, InutilizationForm form, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(form);
        using var response = await http.PostAsJsonAsync("fiscal/admin/v1/inutilizations", new
        {
            cnpj = store.Document, state = store.StateCode, model = form.Model, series = form.Series,
            first = form.First ?? 0, last = form.Last ?? form.First ?? 0, reason = form.Reason,
        }, ct);
        await ThrowIfRefusedAsync(response, ct);
        return await response.Content.ReadFromJsonAsync<FiscalActionResult>(ct) ?? new FiscalActionResult(null, null);
    }

    private static async Task ThrowIfRefusedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict
            or System.Net.HttpStatusCode.UnprocessableEntity or System.Net.HttpStatusCode.ServiceUnavailable)
        {
            var problem = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            throw new GatewayRefusalException(
                problem.TryGetProperty("title", out var t) ? t.GetString() ?? "erro" : "erro",
                problem.TryGetProperty("detail", out var d) ? d.GetString() : null);
        }

        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<OperatorRow>> OperatorsAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<OperatorRow>>("api/admin/v1/operators", ct) ?? [];

    public async Task SetPinAsync(Guid user, string pin, CancellationToken ct = default)
    {
        using var response = await http.PutAsJsonAsync($"api/admin/v1/operators/{user}/pin", new { pin }, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict)
        {
            var problem = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            throw new GatewayRefusalException(
                problem.TryGetProperty("title", out var t) ? t.GetString() ?? "erro" : "erro",
                problem.TryGetProperty("detail", out var d) ? d.GetString() : null);
        }

        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<OwedRefundRow>> OwedRefundsAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<OwedRefundRow>>("api/admin/v1/refunds/owed", ct) ?? [];

    public async Task ConcludeRefundAsync(Guid transaction, string resolution, string concludedBy, string? acquirerNsu, CancellationToken ct = default)
    {
        // The portal's NSU is the refund's own reference; it doubles as the concentrator id, since no concentrator took part.
        var nsu = string.IsNullOrWhiteSpace(acquirerNsu) ? null : acquirerNsu.Trim();
        using var response = await http.PostAsJsonAsync($"api/admin/v1/refunds/{transaction}/conclude",
            new { resolution, onBehalfOf = concludedBy, acquirerNsu = nsu, tefTransactionId = nsu is null ? null : "portal:" + nsu }, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict)
        {
            var problem = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            throw new GatewayRefusalException(
                problem.TryGetProperty("title", out var t) ? t.GetString() ?? "erro" : "erro",
                problem.TryGetProperty("detail", out var d) ? d.GetString() : null);
        }

        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<OwedReversalRow>> OwedReversalsAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<OwedReversalRow>>("api/admin/v1/reversals/owed", ct) ?? [];

    public async Task ResolveReversalAsync(Guid device, string concentratorId, string resolution, string concludedBy, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/admin/v1/reversals/{device}/{Uri.EscapeDataString(concentratorId)}/resolve", new { resolution, onBehalfOf = concludedBy }, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict)
        {
            var problem = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            throw new GatewayRefusalException(
                problem.TryGetProperty("title", out var t) ? t.GetString() ?? "erro" : "erro",
                problem.TryGetProperty("detail", out var d) ? d.GetString() : null);
        }

        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<CancelledReceiptRow>> CancelledReceiptsAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<CancelledReceiptRow>>("api/admin/v1/sales/cancelled-receipts/", ct) ?? [];

    public async Task ConcludeCancelledReceiptAsync(string accessKey, string resolution, string concludedBy, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/admin/v1/sales/cancelled-receipts/{Uri.EscapeDataString(accessKey)}/conclude", new { resolution, onBehalfOf = concludedBy }, ct);
        if (response.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Conflict)
        {
            var problem = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
            throw new GatewayRefusalException(
                problem.TryGetProperty("title", out var t) ? t.GetString() ?? "erro" : "erro",
                problem.TryGetProperty("detail", out var d) ? d.GetString() : null);
        }

        response.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<DivergenceRow>> DivergencesAsync(CancellationToken ct = default) =>
        await http.GetFromJsonAsync<List<DivergenceRow>>($"erp/v1/divergences?tenant={settings.TenantId}", ct) ?? [];

    public async Task ResolveAsync(Guid divergence, string resolution, CancellationToken ct = default)
    {
        using var response = await http.PostAsJsonAsync($"erp/v1/divergences/{divergence}/resolve?tenant={settings.TenantId}", new { resolution, resolvedBy = "admin" }, ct);
        response.EnsureSuccessStatusCode();
    }
}

/// <summary>
/// The Admin's own identity at the gateway: a Keycloak service account with the admin
/// realm role, by client credentials. The token is cached until shortly before expiry.
/// </summary>
public sealed class ServiceAccountTokenHandler(IHttpClientFactory clients, AdminSettings settings, TimeProvider time) : DelegatingHandler
{
    public const string KeycloakClient = "keycloak";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _token;
    private DateTimeOffset _expires;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(cancellationToken));
        return await base.SendAsync(request, cancellationToken);
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (_token is not null && time.GetUtcNow() < _expires) return _token;
        await _gate.WaitAsync(ct);
        try
        {
            if (_token is not null && time.GetUtcNow() < _expires) return _token;
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = settings.ClientId,
                ["client_secret"] = settings.ClientSecret,
            });
            using var response = await clients.CreateClient(KeycloakClient).PostAsync(settings.TokenUrl, form, ct);
            response.EnsureSuccessStatusCode();
            var issued = (await response.Content.ReadFromJsonAsync<TokenResponse>(ct))!;
            (_token, _expires) = (issued.AccessToken, time.GetUtcNow().AddSeconds(Math.Max(issued.ExpiresIn - 30, 5)));
            return _token;
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _gate.Dispose();
        base.Dispose(disposing);
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

public sealed class AdminSettings
{
    public Uri GatewayUrl { get; init; } = new("http://localhost:5100/");

    public Uri TokenUrl { get; init; } = new("http://localhost:8080/realms/retailflow/protocol/openid-connect/token");

    public string ClientId { get; init; } = "retailflow-admin";

    /// <summary>Development value only; a real deployment injects it from the secret store.</summary>
    public string ClientSecret { get; init; } = string.Empty;

    public Guid TenantId { get; init; }
}
