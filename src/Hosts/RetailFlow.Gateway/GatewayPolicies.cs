using System.Security.Claims;

namespace RetailFlow.Gateway;

internal static class GatewayPolicies
{
    public const string Authenticated = "authenticated";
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
