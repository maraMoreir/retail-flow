using RetailFlow.Api.Devices;
using RetailFlow.Api.Tenancy;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Api.Operators;

/// <summary>One person in the back office's list: who they are in Keycloak and whether the till PIN is set.</summary>
internal sealed record OperatorView(Guid Id, string Username, string Name, string? Matricula, IReadOnlyList<string> Roles, bool HasPin, DateTimeOffset? PinUpdatedAt);

internal sealed record SetPinRequest(string Pin);

/// <summary>What a store needs to check its operators offline: no Keycloak password, only the till PIN's hash.</summary>
internal sealed record RosterEntry(Guid Id, string Matricula, string Name, IReadOnlyList<string> Roles, string PinHash);

/// <summary>
/// The till's operators (ADR-0038): Keycloak says who they are, the back office sets the
/// PIN, and each Store Edge downloads the roster to check matrícula and PIN without internet.
/// </summary>
internal static class OperatorEndpoints
{
    public static IEndpointRouteBuilder MapOperatorEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/admin/v1/operators").RequireAuthorization("AdminOnly");

        admin.MapGet("", async (IOperatorSource source, OperatorPins pins, RequestContext context, CancellationToken ct) =>
        {
            var (people, problem) = await ReadAsync(source, ct);
            if (problem is not null) return problem;

            var set = await pins.AllAsync(context.Tenant, ct);
            return Results.Ok(people!.Select(p =>
            {
                var pin = set.TryGetValue(p.Id, out var s) ? s : ((string Hash, DateTimeOffset UpdatedAt)?)null;
                return new OperatorView(p.Id, p.Username, p.Name, p.Matricula, p.Roles, pin is not null, pin?.UpdatedAt);
            }));
        });

        admin.MapPut("/{userId:guid}/pin", async (
            Guid userId, SetPinRequest body, HttpContext http, IOperatorSource source, OperatorPins pins, RequestContext context, CancellationToken ct) =>
        {
            if (!OperatorPin.IsAcceptable(body.Pin))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "operators.weak_pin",
                    detail: "The PIN has 4 to 8 digits, not all the same and not a straight run like 1234.");
            }

            var (people, problem) = await ReadAsync(source, ct);
            if (problem is not null) return problem;
            if (people!.FirstOrDefault(p => p.Id == userId) is not { } person) return Results.NotFound();
            if (person.Matricula is null)
            {
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "operators.no_matricula",
                    detail: "Give this person a matrícula in Keycloak first: the till asks for matrícula and PIN.");
            }

            await pins.SetAsync(context.Tenant, userId, OperatorPin.Hash(body.Pin), EdgeCaller.ActorOf(http.User), ct);
            return Results.NoContent();
        });

        // The store's copy: only people who can actually sign in at a till.
        app.MapGroup(EdgeContractMiddleware.EdgePrefix + "/v1").RequireAuthorization()
            .MapGet("/operators", async (IOperatorSource source, OperatorPins pins, RequestContext context, CancellationToken ct) =>
            {
                var (people, problem) = await ReadAsync(source, ct);
                if (problem is not null) return problem;

                var set = await pins.AllAsync(context.Tenant, ct);
                return Results.Ok(people!
                    .Where(p => p.Matricula is not null && set.ContainsKey(p.Id))
                    .Select(p => new RosterEntry(p.Id, p.Matricula!, p.Name, p.Roles, set[p.Id].Hash)));
            });

        return app;
    }

    private static async Task<(IReadOnlyList<OperatorRecord>? People, IResult? Problem)> ReadAsync(IOperatorSource source, CancellationToken ct)
    {
        try
        {
            return (await source.ListAsync(ct), null);
        }
        catch (HttpRequestException ex)
        {
            // The store keeps its last roster; nothing is lost by answering "later".
            return (null, Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "operators.directory_unavailable", detail: ex.Message));
        }
    }
}
