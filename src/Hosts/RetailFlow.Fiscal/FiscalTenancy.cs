using RetailFlow.Platform.Tenancy;

namespace RetailFlow.Fiscal.Host;

/// <summary>
/// The tenant of a Fiscal call comes from the token (ADR-0014): the device token and the
/// Keycloak token both carry it. A call without one - or, in a single-tenant deployment,
/// naming another chain - is refused before it reaches the database.
/// </summary>
public static class FiscalTenancy
{
    public static IResult Refused() => Results.Problem(
        statusCode: StatusCodes.Status403Forbidden, title: "tenancy.unknown", detail: "The token does not name a tenant this service serves.");

    public static async ValueTask<object?> Required(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var tenancy = context.HttpContext.RequestServices.GetRequiredService<TenancyOptions>();
        return tenancy.Resolve(context.HttpContext.User) is null ? Refused() : await next(context);
    }
}
