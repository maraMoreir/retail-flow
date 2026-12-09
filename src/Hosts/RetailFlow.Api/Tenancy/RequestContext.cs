using System.Security.Claims;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Api.Tenancy;

/// <summary>
/// Who is asking. The tenant is dormant (ADR-0014): one chain, resolved from configuration
/// rather than from the token. The store comes from the device's token - the gateway
/// rate-limits on the same claim - never from the request body, so a till cannot write
/// into another store by editing JSON.
/// </summary>
internal sealed class RequestContext(IConfiguration configuration)
{
    public const string StoreClaim = "store_id";

    public TenantId Tenant { get; } = TenantId.From(
        configuration.GetValue<Guid?>("Tenancy:TenantId")
        ?? throw new InvalidOperationException("Missing required configuration: Tenancy:TenantId."));

    public static StoreId? StoreOf(ClaimsPrincipal user) =>
        Guid.TryParse(user?.FindFirstValue(StoreClaim), out var store) && store != Guid.Empty ? StoreId.From(store) : null;
}
