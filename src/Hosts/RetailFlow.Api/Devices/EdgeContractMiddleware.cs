using RetailFlow.DeviceManagement.Contracts;

namespace RetailFlow.Api.Devices;

/// <summary>
/// Gatekeeper for the edge-cloud API (everything under <c>/edge</c>). A contract older
/// than the window gets 426 with the minimum version; a newer one gets 400, because the
/// cloud has no adapter for it. Health checks, OpenAPI and <c>/device/recovery</c> sit
/// outside <c>/edge</c> on purpose: a store that fell behind must still reach the way back.
/// </summary>
internal sealed class EdgeContractMiddleware(RequestDelegate next, ContractWindow window)
{
    public const string EdgePrefix = "/edge";

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments(EdgePrefix))
        {
            await next(context);
            return;
        }

        switch (window.Evaluate(context.Request.Headers[ContractWindow.ContractHeader]))
        {
            case ContractVerdict.Supported:
                await next(context);
                return;

            case ContractVerdict.UpgradeRequired:
                context.Response.Headers.Upgrade = $"retailflow-contract/{window.Minimum}";
                await Results.Problem(
                    statusCode: StatusCodes.Status426UpgradeRequired,
                    title: "Contract version no longer supported",
                    detail: $"Minimum contract version is {window.Minimum}. Update through GET /device/recovery.")
                    .ExecuteAsync(context);
                return;

            case ContractVerdict.Unknown:
                await Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Unknown contract version",
                    detail: $"The newest contract this cloud accepts is {window.Current}.")
                    .ExecuteAsync(context);
                return;

            default:
                await Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Contract version required",
                    detail: $"Declare it in the {ContractWindow.ContractHeader} header.")
                    .ExecuteAsync(context);
                return;
        }
    }
}
