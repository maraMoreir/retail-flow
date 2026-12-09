using RetailFlow.Api.Tenancy;

namespace RetailFlow.Api.Stores;

internal static class StoreEndpoints
{
    public static IEndpointRouteBuilder MapStoreEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/admin/v1/stores").RequireAuthorization("AdminOnly");

        admin.MapGet("", (StoreDirectory stores, RequestContext context, CancellationToken ct) => stores.ListAsync(context.Tenant.Value, ct));

        admin.MapPut("/{id:guid}", async (Guid id, StoreRequest body, StoreDirectory stores, RequestContext context, CancellationToken ct) =>
        {
            var (store, problem) = StoreRules.Check(id, body);
            if (store is null) return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: problem);

            return await stores.SaveAsync(context.Tenant.Value, store, ct)
                ? Results.NoContent()
                : Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "stores.code_taken", detail: $"Code {store.Code} belongs to another store.");
        });

        return app;
    }
}
