namespace RetailFlow.StoreEdge.LocalApi;

/// <summary>
/// C4 "Local API": the POS App's only contract. It is the same with the link up or down,
/// so the till never needs to know which mode the store is in - there is deliberately
/// no "online/offline" endpoint here.
/// </summary>
internal static class LocalApiEndpoints
{
    public static IEndpointRouteBuilder MapLocalApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health/live", () => Results.Ok());

        var api = app.MapGroup("/local/v1");

        // The sale and cash flows land with the Sale aggregate and the SQLite
        // persistence of CashSession. 501 until then, never a fake success.
        api.MapPost("/sales", () => Results.StatusCode(StatusCodes.Status501NotImplemented));
        api.MapPost("/cash-sessions", () => Results.StatusCode(StatusCodes.Status501NotImplemented));

        return app;
    }
}
