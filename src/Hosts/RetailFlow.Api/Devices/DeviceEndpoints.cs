using RetailFlow.DeviceManagement.Contracts;

namespace RetailFlow.Api.Devices;

internal static class DeviceEndpoints
{
    /// <summary>
    /// <c>GET /device/recovery</c> - frozen. Never versioned, never changed, no auth
    /// beyond the rate limit at the gateway: it is the only path back for a store whose
    /// contract fell out of the window (ADR-0023, ADR-0025). Changing its shape would
    /// strand exactly the stores that need it.
    /// </summary>
    public static IEndpointRouteBuilder MapDeviceEndpoints(this IEndpointRouteBuilder app, IConfiguration configuration)
    {
        var updateChannel = configuration["EdgeContract:RecoveryPackageUrl"] ?? string.Empty;

        app.MapGet("/device/recovery", (ContractWindow window) => Results.Ok(new
        {
            minimumContract = window.Minimum,
            currentContract = window.Current,
            packageUrl = updateChannel,
        }))
        .AllowAnonymous()
        .ExcludeFromDescription();

        return app;
    }
}
