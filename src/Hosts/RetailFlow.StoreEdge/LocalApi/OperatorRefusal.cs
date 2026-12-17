using RetailFlow.StoreEdge.Cashier;

namespace RetailFlow.StoreEdge.LocalApi;

/// <summary>What the till hears when a matrícula and PIN did not pass (ADR-0038).</summary>
internal static class OperatorRefusal
{
    public static LocalOutcome? Of(OperatorVerdict verdict)
    {
        ArgumentNullException.ThrowIfNull(verdict);
        return verdict.Check switch
        {
            OperatorCheck.Ok or OperatorCheck.NoRoster => null,
            OperatorCheck.Locked => LocalOutcome.Fail(StatusCodes.Status423Locked, "operators.locked",
                $"Too many wrong PINs; try again after {verdict.LockedUntil:HH:mm}."),
            OperatorCheck.NotAllowed => LocalOutcome.Fail(StatusCodes.Status403Forbidden, "operators.not_allowed",
                "This person cannot authorize this step."),
            _ => LocalOutcome.Fail(StatusCodes.Status401Unauthorized, "operators.invalid", "Matrícula or PIN does not match."),
        };
    }
}
