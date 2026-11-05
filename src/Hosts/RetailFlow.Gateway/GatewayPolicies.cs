using System.Security.Claims;

namespace RetailFlow.Gateway;

internal static class GatewayPolicies
{
    public const string Authenticated = "authenticated";
    public const string Admin = "admin";

    /// <summary>Keycloak puts realm roles in a nested JSON claim: realm_access.roles.</summary>
    public static bool HasRealmRole(ClaimsPrincipal user, string role)
    {
        ArgumentNullException.ThrowIfNull(user);
        foreach (var claim in user.FindAll("realm_access"))
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(claim.Value);
                if (json.RootElement.TryGetProperty("roles", out var roles)
                    && roles.EnumerateArray().Any(r => r.GetString() == role)) return true;
            }
            catch (System.Text.Json.JsonException)
            {
                // a malformed claim grants nothing
            }
        }

        return false;
    }
    public const string PerStore = "per-store";
    public const string DeviceScheme = "Device";
    public const string DeviceIssuer = "retailflow-devices";
}

internal sealed class StoreRateLimitOptions
{
    public const string SectionName = "RateLimit";

    public int PerSecond { get; init; } = 50;

    public int Burst { get; init; } = 200;
}

/// <summary>
/// The partition key for rate limiting: the store in the device's token. Requests that
/// carry no store (an unauthenticated recovery call) share one small bucket per address.
/// </summary>
internal static class StorePartition
{
    public const string StoreClaim = "store_id";

    public static string KeyOf(HttpContext context) =>
        context.User.FindFirstValue(StoreClaim) is { Length: > 0 } store
            ? $"store:{store}"
            : $"anonymous:{context.Connection.RemoteIpAddress}";
}
