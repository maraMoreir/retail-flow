using RetailFlow.Sales;
using RetailFlow.SharedKernel.Results;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.Returns;

/// <summary>One returned item as the till sends it: the sale line, how much, and the reason's code.</summary>
public sealed record CountedItem(int SaleLine, decimal Quantity, string? Reason);

/// <summary>
/// A return already done at the counter, replayed on the aggregate: start, add every item,
/// submit, approve when above the limit, complete. The Store Edge runs it at the counter
/// and the cloud runs it again on sync with its own copy of the sale and history - the
/// same rules in both places, written once, so the two can only disagree on the data.
/// </summary>
public static class ReturnAtCounter
{
    private static readonly Dictionary<string, ReturnReason> Reasons = new(StringComparer.OrdinalIgnoreCase)
    {
        ["defect"] = ReturnReason.Defect,
        ["regret"] = ReturnReason.Regret,
        ["divergence"] = ReturnReason.Divergence,
        ["warranty"] = ReturnReason.Warranty,
    };

    public static Result<Return> Record(
        ReturnId id,
        Sale sale,
        ReturnHistory history,
        Guid operatorId,
        IEnumerable<CountedItem> items,
        Guid? approvedBy,
        Guid? exchangeId,
        ReturnSettings settings,
        DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(settings);
        var started = Return.Start(id, sale, history, operatorId, at, exchangeId);
        if (started.IsFailure) return started;
        var ret = started.Value;

        foreach (var item in items)
        {
            if (!Reasons.TryGetValue(item.Reason ?? string.Empty, out var reason))
            {
                return Result.Failure<Return>(CounterErrors.UnknownReason(item.Reason));
            }

            if (item.Quantity <= 0m || decimal.Round(item.Quantity, Quantity.MaxDecimals) != item.Quantity)
            {
                return Result.Failure<Return>(CounterErrors.InvalidQuantity(item.SaleLine));
            }

            var added = ret.AddItem(item.SaleLine, Quantity.Of(item.Quantity), reason, settings);
            if (added.IsFailure) return Result.Failure<Return>(added.Error);
        }

        var submitted = ret.Submit(settings);
        if (submitted.IsFailure) return Result.Failure<Return>(submitted.Error);
        if (ret.Status == ReturnStatus.AwaitingApproval)
        {
            if (approvedBy is not { } manager) return Result.Failure<Return>(CounterErrors.ApprovalRequired(settings.ApprovalLimit));
            var approved = ret.Approve(manager);
            if (approved.IsFailure) return Result.Failure<Return>(approved.Error);
        }

        var completed = ret.Complete(at);
        return completed.IsFailure ? Result.Failure<Return>(completed.Error) : Result.Success(ret);
    }

    public static string CodeOf(ReturnReason reason) => reason.ToString().ToLowerInvariant();
}

public static class CounterErrors
{
    public static Error UnknownReason(string? reason) => Error.Validation("returns.unknown_reason", $"Unknown return reason '{reason}'.");

    public static Error InvalidQuantity(int line) => Error.Validation("returns.invalid_quantity", $"Line {line}: the quantity must be positive, with at most {Quantity.MaxDecimals} decimals.");

    public static Error ApprovalRequired(decimal limit) => Error.Conflict(
        "returns.approval_required", $"Returns above {limit:F2} need a manager's approval.");
}
