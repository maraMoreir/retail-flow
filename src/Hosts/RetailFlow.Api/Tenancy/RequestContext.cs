using System.Security.Claims;
using RetailFlow.Platform.Tenancy;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Api.Tenancy;

/// <summary>
/// Who is asking. The tenant comes from the token (ADR-0014) - the device token and the
/// Keycloak token both carry a <c>tenant</c> claim; a single-tenant deployment accepts a
/// token without it as its own chain. <see cref="TenantGate"/> resolves it once per request,
/// before any endpoint runs, and refuses the request when there is none. The store comes
/// from the device's token - the gateway rate-limits on the same claim - never from the
/// request body, so a till cannot write into another store by editing JSON.
/// </summary>
internal sealed class RequestContext(TenantScope scope)
{
    public const string StoreClaim = "store_id";

    public TenantId Tenant => scope.Current
        ?? throw new InvalidOperationException("No tenant in this request: the endpoint is anonymous or the gate did not run.");

    public static StoreId? StoreOf(ClaimsPrincipal user) =>
        Guid.TryParse(user?.FindFirstValue(StoreClaim), out var store) && store != Guid.Empty ? StoreId.From(store) : null;
}

/// <summary>
/// Fail closed: an authenticated request whose token names no tenant this deployment
/// serves is answered 403 here, and nothing reaches the database. Anonymous endpoints
/// (health, device enrollment) pass with no tenant - and row-level security shows them none.
/// </summary>
internal static class TenantGate
{
    public static async Task Run(HttpContext context, RequestDelegate next)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var tenancy = context.RequestServices.GetRequiredService<TenancyOptions>();
            if (tenancy.Resolve(context.User) is not { } tenant)
            {
                await Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "tenancy.unknown",
                    detail: "The token does not name a tenant this service serves.").ExecuteAsync(context);
                return;
            }

            context.RequestServices.GetRequiredService<TenantScope>().Current = tenant;
        }

        await next(context);
    }
}
