using System.Net.Http.Headers;
using System.Text;
using RetailFlow.ErpConnector.Adapters;
using RetailFlow.ErpIntegration.Capabilities;
using RetailFlow.ErpIntegration.Ports;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.ErpConnector;

/// <summary>One customer's ERP, as configured: which adapter, where it lives, who owns its divergences.</summary>
public sealed class ErpClientOptions
{
    public Guid TenantId { get; init; }

    public string Adapter { get; init; } = "SAP";

    public Uri? BaseUrl { get; init; }

    public string? Inbound { get; init; }

    public string? Outbound { get; init; }

    public string DivergenceOwner { get; init; } = "integracao@rede";

    /// <summary>
    /// The ERP's technical user. Kept out of appsettings: user-secrets in development, the
    /// environment or a vault in production.
    /// </summary>
    public string? Username { get; init; }

    public string? Password { get; init; }

    /// <summary>SAP's mandante (sap-client). Sent as a header, so no URL has to carry it.</summary>
    public string? Client { get; init; }

    /// <summary>
    /// SAP: the sales organization (and, optionally, distribution channel) whose prices this
    /// tenant's stores charge. Without it every organization's prices come in, and a material
    /// priced in two of them has two list prices.
    /// </summary>
    public string? SalesOrganization { get; init; }

    public string? DistributionChannel { get; init; }
}

/// <summary>A configured client: its adapter and the pipeline resolved from it - once, at startup.</summary>
public sealed record ErpClient(TenantId Tenant, IErpAdapter Adapter, SyncPipeline Pipeline, string DivergenceOwner);

/// <summary>
/// The clients this connector serves. Building them resolves each pipeline, so a client
/// whose adapter disagrees with its declared capabilities stops the process at boot
/// (ADR-0024), before the first cycle.
/// </summary>
public sealed class ErpClients
{
    private readonly Dictionary<TenantId, ErpClient> _clients;

    public ErpClients(IEnumerable<ErpClientOptions> options, IHttpClientFactory http)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(http);
        _clients = options.Select(o =>
        {
            IErpAdapter adapter = o.Adapter switch
            {
                "SAP" => new SapAdapter(Http(http, o), o.SalesOrganization is { Length: > 0 } org ? new SapPricingScope(org, o.DistributionChannel) : null),
                "Protheus" => new ProtheusAdapter(Http(http, o)),
                "Sankhya" => new SankhyaAdapter(new FolderFileDrop(o.Inbound ?? "erp/inbound", o.Outbound ?? "erp/outbound")),
                _ => throw new InvalidOperationException($"No adapter named {o.Adapter}."),
            };
            var tenant = TenantId.From(o.TenantId);
            return new ErpClient(tenant, adapter, CapabilityResolver.Resolve(adapter), o.DivergenceOwner);
        }).ToDictionary(c => c.Tenant);
    }

    public IReadOnlyCollection<ErpClient> All => _clients.Values;

    public ErpClient? For(TenantId tenant) => _clients.TryGetValue(tenant, out var c) ? c : null;

    private static HttpClient Http(IHttpClientFactory factory, ErpClientOptions o)
    {
        var client = factory.CreateClient("erp:" + o.TenantId);
        client.BaseAddress = o.BaseUrl ?? throw new InvalidOperationException($"ERP client {o.TenantId} ({o.Adapter}) has no BaseUrl.");
        client.Timeout = TimeSpan.FromSeconds(30);
        if (!string.IsNullOrEmpty(o.Username))
        {
            if (string.IsNullOrEmpty(o.Password)) throw new InvalidOperationException($"ERP client {o.TenantId} ({o.Adapter}) has a Username but no Password.");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{o.Username}:{o.Password}")));
        }

        if (!string.IsNullOrEmpty(o.Client)) client.DefaultRequestHeaders.Add("sap-client", o.Client);
        return client;
    }
}
