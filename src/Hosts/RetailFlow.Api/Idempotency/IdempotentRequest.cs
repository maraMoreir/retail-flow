using System.Security.Cryptography;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Api.Idempotency;

/// <summary>
/// The HTTP half of ADR-0004: reads <c>Idempotency-Key</c>, hashes the body, and turns
/// what the store found into a response. The store half - writing the key in the
/// transaction of the effect - is <see cref="IIdempotencyStore"/>; the endpoint calls
/// <see cref="BeginAsync"/> after joining that transaction and before doing anything.
/// </summary>
internal sealed class IdempotentRequest
{
    public const string Header = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";

    public IdempotencyKey Key { get; }

    public byte[] Body { get; }

    private readonly string _endpoint;

    private IdempotentRequest(IdempotencyKey key, string endpoint, byte[] body)
    {
        Key = key;
        _endpoint = endpoint;
        Body = body;
    }

    /// <summary>A missing or malformed key is a 400: without it, a retry cannot be told from a new sale.</summary>
    public static async Task<(IdempotentRequest? Request, IResult? Rejection)> ReadAsync(HttpContext http, string endpoint)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (!Guid.TryParse(http.Request.Headers[Header], out var raw) || raw == Guid.Empty)
        {
            return (null, Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Idempotency-Key required",
                detail: "Every write from the POS carries a client-generated UUID, stable across retries (ADR-0004)."));
        }

        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, http.RequestAborted);
        return (new IdempotentRequest(IdempotencyKey.From(raw), endpoint, buffer.ToArray()), null);
    }

    /// <summary>Null means proceed; otherwise the response to return without doing the work.</summary>
    public async Task<IResult?> BeginAsync(IIdempotencyStore store, TenantId tenant, HttpContext http, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(http);
        var begin = await store.TryBeginAsync(tenant, Key, _endpoint, SHA256.HashData(Body), cancellationToken);

        switch (begin.Outcome)
        {
            case IdempotencyOutcome.Proceed:
                return null;

            case IdempotencyOutcome.AlreadyCompleted:
                http.Response.Headers[ReplayedHeader] = "true";
                return Results.Content(begin.ResponseJson ?? "{}", "application/json", statusCode: begin.StatusCode ?? StatusCodes.Status200OK);

            case IdempotencyOutcome.PayloadMismatch:
                return Results.Problem(
                    statusCode: StatusCodes.Status409Conflict,
                    title: "Idempotency-Key reused with a different request",
                    detail: "Same key, different body is a client bug, never a retry - answering with the first response would silently drop this one.");

            default:
                http.Response.Headers.RetryAfter = "1";
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "An attempt with this Idempotency-Key is in progress");
        }
    }

    public Task CompleteAsync(IIdempotencyStore store, TenantId tenant, int statusCode, string responseJson, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        return store.CompleteAsync(tenant, Key, statusCode, responseJson, cancellationToken);
    }
}
