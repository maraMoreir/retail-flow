using RetailFlow.Api.Devices;
using RetailFlow.Api.Tenancy;
using RetailFlow.Contracts.Customers;
using RetailFlow.Customers;
using RetailFlow.Customers.Persistence;

namespace RetailFlow.Api.Customers;

/// <summary>The customer replica's door from the ERP Connector. Idempotent: the same change twice writes nothing the second time.</summary>
public static class CustomersChangedHandler
{
    public static Task Handle(CustomersChangedV1 change, CustomerStore customers, CancellationToken cancellationToken) =>
        customers.ApplyAsync(change, cancellationToken);
}

/// <summary>A CPF, in a body - never in a URL, a query string or a log (ADR-0027).</summary>
internal sealed record DocumentRequest(string? Document);

/// <summary>
/// Personal data, one customer at a time (ADR-0027). A till identifies the customer it is
/// selling to; it never downloads the base. Each endpoint takes the CPF in a POST body,
/// so it cannot land in an access log or a proxy's URL history, and each call is itself
/// recorded in the access audit, found or not.
/// </summary>
internal static class CustomerEndpoints
{
    public static IEndpointRouteBuilder MapCustomerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup(EdgeContractMiddleware.EdgePrefix + "/v1").RequireAuthorization().MapPost("/customers/lookup", async (
            DocumentRequest body, HttpContext http, DeviceRegistry devices, CustomerStore customers, DocumentFingerprint fingerprints,
            RequestContext context, CancellationToken ct) =>
        {
            var (store, refused) = await EdgeCaller.StoreOfAsync(http, devices, ct);
            if (refused is not null) return refused;
            if (fingerprints.Of(body?.Document) is null) return InvalidDocument();

            var card = await customers.LookupAsync(context.Tenant.Value, body!.Document!, new Accessor(EdgeCaller.ActorOf(http.User), store.Value), ct);
            return card is null ? Results.NotFound() : Results.Ok(card);
        });

        var admin = app.MapGroup("/admin/v1/customers").RequireAuthorization("AdminOnly");

        // LGPD art. 18, VI. The answer says what was erased and what the law keeps, and why.
        admin.MapPost("/erasures", async (DocumentRequest body, HttpContext http, CustomerStore customers, RequestContext context, CancellationToken ct) =>
            await customers.EraseAsync(context.Tenant.Value, body?.Document ?? string.Empty, new Accessor(EdgeCaller.ActorOf(http.User), null), ct)
                is { } answer ? Results.Ok(ErasureResponse.Of(answer)) : InvalidDocument());

        // LGPD art. 18, VII and art. 37: who touched this person's data, when, from where, why.
        admin.MapPost("/accesses", async (DocumentRequest body, HttpContext http, CustomerStore customers, RequestContext context, CancellationToken ct) =>
            await customers.AccessesAsync(context.Tenant.Value, body?.Document ?? string.Empty, new Accessor(EdgeCaller.ActorOf(http.User), null), cancellationToken: ct)
                is { } accesses
                ? Results.Ok(accesses.Select(a => new { a.Id, a.CustomerId, a.Actor, a.StoreId, purpose = CustomerStore.NameOf(a.Purpose), a.Found, a.At }))
                : InvalidDocument());

        return app;
    }

    private static IResult InvalidDocument() =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "customers.invalid_document", detail: "document must be a valid CPF");
}

/// <summary>The erasure answer on the wire: categories by their snake_case names, the law by its URN.</summary>
internal sealed record ErasureResponse(
    Guid ErasureId, DateTimeOffset At, bool FoundInReplica, IReadOnlyList<string> Erased,
    IReadOnlyList<ErasureResponse.Kept> Retained, string SystemOfRecord)
{
    internal sealed record Kept(string Category, string Basis, string Retention, string LegalReference);

    public static ErasureResponse Of(ErasureAnswer answer) => new(
        answer.ErasureId, answer.At, answer.FoundInReplica,
        [.. answer.Erased.Select(c => Snake(c.ToString()))],
        [.. answer.Retained.Select(r => new Kept(Snake(r.Category.ToString()), Snake(r.Basis.ToString()), r.Retention, r.LegalReference))],
        answer.SystemOfRecord);

    private static string Snake(string name) => System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(name);
}
