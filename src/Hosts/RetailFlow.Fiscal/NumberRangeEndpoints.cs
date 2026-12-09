using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Fiscal.Host;

internal sealed record LeaseRequest(Guid DeviceId, string Cnpj, int Model, int Series, int Size);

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
        app.MapPost("/fiscal/v1/number-ranges/lease", async (LeaseRequest request, HttpContext http, NumberRangeAllocator allocator, IConfiguration configuration, CancellationToken ct) =>
        {
            if (request.DeviceId == Guid.Empty || request.Cnpj is not { Length: 14 } || request.Model is not (55 or 65))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid lease request");
            }

            // A device leases for itself only: the body names the device, the token proves it.
            if (DeviceAuthentication.DeviceOf(http.User) != request.DeviceId)
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "fiscal.device_mismatch", detail: "A device leases numbers for itself only.");
            }

            var tenant = TenantId.From(configuration.GetValue<Guid?>("Tenancy:TenantId")
                ?? throw new InvalidOperationException("Missing required configuration: Tenancy:TenantId."));
            try
            {
                var lease = await allocator.LeaseAsync(tenant, request.Cnpj, request.Model, request.Series, DeviceId.From(request.DeviceId), request.Size, ct);
                return Results.Created($"/fiscal/v1/number-ranges/{request.Model}/{request.Series}/{lease.Start}", lease);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid block size", detail: ex.Message);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Series exhausted", detail: ex.Message);
            }
        }).RequireAuthorization(DeviceAuthentication.Policy);

        return app;
    }
}
