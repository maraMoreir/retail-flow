namespace RetailFlow.Fiscal.Host;

/// <summary>
/// Number-range leasing (partitioning pillar): the cloud hands each device a disjoint
/// block of NFC-e numbers per series, so a store numbers its documents without asking
/// anyone - online or offline. The Store Edge's Cloud Sync Worker calls this through
/// the API Gateway when its local range runs low.
/// </summary>
internal static class NumberRangeEndpoints
{
    public static IEndpointRouteBuilder MapNumberRangeEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/fiscal/v1/number-ranges");

        // Not implemented yet (Fase 2). 501 rather than a fake range: a store that
        // believed it had numbers it does not own would issue duplicate documents.
        group.MapPost("/lease", () => Results.StatusCode(StatusCodes.Status501NotImplemented));

        return app;
    }
}
