using System.Security.Claims;
using System.Threading.RateLimiting;

namespace RetailFlow.Gateway;

/// <summary>
/// The tenant of a request, from its token (ADR-0014): the <c>tenant</c> claim, which the
/// device token and Keycloak (a user attribute) both carry. A single-tenant deployment
/// (<c>Tenancy:Mode</c> Single, the default) accepts a token without the claim as its own
/// chain and refuses one that names another; a multi-tenant one requires the claim.
///
/// The Gateway then speaks for the caller: it drops any <see cref="Header"/> the client
/// sent, sets its own, and refuses a <c>tenant</c> query parameter that disagrees - the
/// back office still names the tenant in the query for the ERP connector, and the token
/// now has the final word.
/// </summary>
internal sealed class GatewayTenancy
{
    public const string SectionName = "Tenancy";
    public const string Claim = "tenant";
    public const string Header = "X-RetailFlow-Tenant";

    public string Mode { get; init; } = "Single";
    public Guid? TenantId { get; init; }

    public Guid? Resolve(ClaimsPrincipal user)
    {
        var claimed = Guid.TryParse(user.FindFirstValue(Claim), out var t) && t != Guid.Empty ? t : (Guid?)null;
        if (string.Equals(Mode, "Multi", StringComparison.OrdinalIgnoreCase)) return claimed;
        if (TenantId is not { } configured || configured == Guid.Empty) return null; // misconfigured: nobody gets through
        return claimed is null || claimed == configured ? configured : null;
    }

    public async Task Stamp(HttpContext context, RequestDelegate next)
    {
        context.Request.Headers.Remove(Header);
        if (context.User.Identity?.IsAuthenticated != true)
        {
            await next(context);
            return;
        }

        if (Resolve(context.User) is not { } tenant
            || (context.Request.Query.TryGetValue("tenant", out var asked) && asked.Count > 0
                && !(Guid.TryParse(asked[0], out var q) && q == tenant)))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { title = "tenancy.unknown", status = 403, detail = "The token does not name this tenant." });
            return;
        }

        context.Items[Claim] = tenant;
        context.Request.Headers[Header] = tenant.ToString("D");
        await next(context);
    }
}

/// <summary>
/// <c>TenantLimits</c>: what one chain may spend, so a noisy tenant cannot starve the
/// rest (ADR-0014). A token bucket for the rate and a daily window for the quota, per
/// tenant, with per-tenant overrides. Held in memory, per Gateway instance: with N
/// instances behind a balancer the effective limit is up to N times this - good enough
/// against a runaway client, not a billing meter.
/// </summary>
internal sealed class TenantLimitOptions
{
    public const string SectionName = "TenantLimits";

    public int PerSecond { get; init; } = 200;
    public int Burst { get; init; } = 1000;

    /// <summary>Requests per UTC day; 0 means unlimited.</summary>
    public int DailyQuota { get; init; }

    public Dictionary<Guid, TenantLimitOverride> Tenants { get; init; } = [];

    public (int PerSecond, int Burst, int DailyQuota) For(Guid tenant) => Tenants.TryGetValue(tenant, out var o)
        ? (o.PerSecond ?? PerSecond, o.Burst ?? Burst, o.DailyQuota ?? DailyQuota)
        : (PerSecond, Burst, DailyQuota);

    /// <summary>The global limiter: requests without a tenant (anonymous) pass here; the per-store policy still applies.</summary>
    public PartitionedRateLimiter<HttpContext> Limiter() => PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<HttpContext, Guid>(context => context.Items[GatewayTenancy.Claim] is Guid tenant
            ? RateLimitPartition.GetTokenBucketLimiter(tenant, t => new TokenBucketRateLimiterOptions
            {
                TokenLimit = For(t).Burst,
                TokensPerPeriod = For(t).PerSecond,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                QueueLimit = 0,
            })
            : RateLimitPartition.GetNoLimiter(Guid.Empty)),
        PartitionedRateLimiter.Create<HttpContext, Guid>(context => context.Items[GatewayTenancy.Claim] is Guid tenant && For(tenant).DailyQuota > 0
            ? RateLimitPartition.GetFixedWindowLimiter(tenant, t => new FixedWindowRateLimiterOptions
            {
                PermitLimit = For(t).DailyQuota,
                Window = TimeSpan.FromDays(1),
                QueueLimit = 0,
            })
            : RateLimitPartition.GetNoLimiter(Guid.Empty)));
}

internal sealed class TenantLimitOverride
{
    public int? PerSecond { get; init; }
    public int? Burst { get; init; }
    public int? DailyQuota { get; init; }
}
