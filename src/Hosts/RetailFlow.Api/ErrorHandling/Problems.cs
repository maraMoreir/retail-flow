using RetailFlow.SharedKernel.Results;

namespace RetailFlow.Api.ErrorHandling;

/// <summary>Domain errors as RFC 9457 problem details, with the domain's code kept for clients.</summary>
internal static class Problems
{
    public static IResult From(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var status = error.Type switch
        {
            ErrorType.Validation => StatusCodes.Status422UnprocessableEntity,
            ErrorType.NotFound => StatusCodes.Status404NotFound,
            ErrorType.Conflict => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest,
        };

        return Results.Problem(
            statusCode: status,
            title: error.Code,
            detail: error.Message,
            extensions: new Dictionary<string, object?> { ["code"] = error.Code });
    }

    public static IResult Conflict(string code, string detail) =>
        From(Error.Conflict(code, detail));
}
