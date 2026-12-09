using System.Security.Claims;
using RetailFlow.Api.Tenancy;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Api.Devices;

/// <summary>
/// The gate every Store Edge call goes through: the token must name a store, and a device
/// revoked while its token is still valid stops at its next attempt (ADR-0026).
/// </summary>
internal static class EdgeCaller
{
    /// <returns>The calling store, or a refusal to return as-is.</returns>
    public static async Task<(StoreId Store, IResult? Refused)> StoreOfAsync(HttpContext http, DeviceRegistry devices, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(devices);
        if (RequestContext.StoreOf(http.User) is not { } store)
        {
            return (default, Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "The token carries no store"));
        }

        if (http.User.FindFirst("typ")?.Value == "device"
            && (!Guid.TryParse(http.User.FindFirst("sub")?.Value, out var deviceId)
                || await devices.GetAsync(deviceId, ct) is not { Device.Status: DeviceManagement.DeviceStatus.Active }))
        {
            return (default, Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "devices.not_active"));
        }

        return (store, null);
    }

    /// <summary>Who is calling, as an audit trail names them: the device or the user, never a CPF.</summary>
    public static string ActorOf(ClaimsPrincipal user)
    {
        ArgumentNullException.ThrowIfNull(user);
        var subject = user.FindFirstValue("sub") ?? "unknown";
        return user.FindFirstValue("typ") == "device" ? "device:" + subject : user.FindFirstValue("preferred_username") ?? "user:" + subject;
    }
}
