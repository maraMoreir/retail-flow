using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Fiscal.Host;

/// <summary>
/// <c>/fiscal/admin/v1</c>: the back office's fiscal screens - find a document, preview its
/// DANFE, cancel it, inutilise numbers. Admin role only (<see cref="AdminAuthentication"/>).
/// </summary>
public static class FiscalAdminEndpoints
{
    public static IEndpointRouteBuilder MapFiscalAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/fiscal/admin/v1").RequireAuthorization(AdminAuthentication.Policy);

        admin.MapGet("/documents", async (string? search, string? status, int? page, int? pageSize, FiscalAdminStore store, IConfiguration configuration, CancellationToken ct) =>
        {
            var (skip, take) = Paging(page, pageSize);
            var (items, total) = await store.SearchAsync(Tenant(configuration), search, status, skip, take, ct);
            return Results.Ok(new { items, total });
        });

        admin.MapGet("/documents/{id:guid}", async (Guid id, FiscalAdministration fiscal, IConfiguration configuration, CancellationToken ct) =>
            await fiscal.DetailAsync(Tenant(configuration), id, ct) is { } detail ? Results.Ok(detail) : Results.NotFound());

        admin.MapPost("/documents/{id:guid}/cancellation", async (Guid id, CancellationRequest request, HttpContext http, FiscalAdministration fiscal, IConfiguration configuration, CancellationToken ct) =>
            ToHttp(await fiscal.CancelAsync(Tenant(configuration), id, request.Reason, AdminAuthentication.Who(http.User), ct)));

        admin.MapGet("/inutilizations", async (int? page, int? pageSize, FiscalAdminStore store, IConfiguration configuration, CancellationToken ct) =>
        {
            var (skip, take) = Paging(page, pageSize);
            var (items, total) = await store.InutilizationsAsync(Tenant(configuration), skip, take, ct);
            return Results.Ok(new { items, total });
        });

        admin.MapPost("/inutilizations", async (InutilizationRequest request, HttpContext http, FiscalAdministration fiscal, IConfiguration configuration, CancellationToken ct) =>
            ToHttp(await fiscal.InutilizeAsync(Tenant(configuration), request, AdminAuthentication.Who(http.User), ct)));

        return app;
    }

    private static (int Skip, int Take) Paging(int? page, int? pageSize)
    {
        var size = Math.Clamp(pageSize ?? 20, 1, 100);
        return ((Math.Max(page ?? 1, 1) - 1) * size, size);
    }

    private static TenantId Tenant(IConfiguration configuration) => TenantId.From(configuration.GetValue<Guid?>("Tenancy:TenantId")
        ?? throw new InvalidOperationException("Missing required configuration: Tenancy:TenantId."));

    private static IResult ToHttp(AdminResult result) => result.Verdict switch
    {
        AdminVerdict.Done => Results.Ok(new { protocol = result.Protocol, message = result.Detail }),
        AdminVerdict.NotFound => Results.NotFound(),
        AdminVerdict.Refused => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "fiscal.refused", detail: result.Detail),
        AdminVerdict.Rejected => Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "fiscal.sefaz_rejected", detail: "A SEFAZ recusou: " + result.Detail),
        _ => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "fiscal.unavailable", detail: result.Detail),
    };
}
