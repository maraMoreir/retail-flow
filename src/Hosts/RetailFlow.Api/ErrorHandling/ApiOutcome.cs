using RetailFlow.Api.Idempotency;
using RetailFlow.SharedKernel.Results;

namespace RetailFlow.Api.ErrorHandling;

/// <summary>
/// What a write concluded, independent of HTTP: the POST endpoints turn it into a
/// response, the edge sync endpoint into a per-message verdict. One recorder, two doors,
/// the same idempotency behind both.
/// </summary>
internal sealed record ApiOutcome(int Status, string? Json, string? Code = null, string? Detail = null, bool Replayed = false, bool RetryAfter = false)
{
    public bool Succeeded => Status is >= 200 and < 300;

    public static ApiOutcome Ok(int status, string json, bool replayed = false) => new(status, json, Replayed: replayed);

    public static ApiOutcome Fail(int status, string code, string? detail = null, bool retryAfter = false) => new(status, null, code, detail, RetryAfter: retryAfter);

    public static ApiOutcome Conflict(string code, string detail, bool retryAfter = false) => Fail(StatusCodes.Status409Conflict, code, detail, retryAfter);

    public static ApiOutcome From(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return Fail(error.Type switch
        {
            ErrorType.Validation => StatusCodes.Status422UnprocessableEntity,
            ErrorType.NotFound => StatusCodes.Status404NotFound,
            ErrorType.Conflict => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest,
        }, error.Code, error.Message);
    }

    public IResult ToHttp(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (Replayed) http.Response.Headers[IdempotentRequest.ReplayedHeader] = "true";
        if (RetryAfter) http.Response.Headers.RetryAfter = "1";
        return Json is not null
            ? Results.Content(Json, "application/json", statusCode: Status)
            : Results.Problem(statusCode: Status, title: Code, detail: Detail, extensions: new Dictionary<string, object?> { ["code"] = Code });
    }
}
