using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace RetailFlow.Admin.Gateway;

public sealed record DeviceRow(
    Guid Id, Guid Store, string Status, string Ring, string? Version, string UpdateStatus, DateTimeOffset? LastSeen,
    string? CertificateThumbprint, DateTimeOffset? CertificateNotAfter, string? CertificateStage, bool Silent, IReadOnlyList<string> Alerts);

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
