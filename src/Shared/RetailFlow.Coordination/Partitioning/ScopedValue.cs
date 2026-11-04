using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Coordination.Partitioning;

/// <summary>A parameter value together with where it applies and from when.</summary>
public sealed record ScopedValue<T>(ParameterScope Scope, T Value, DateTimeOffset ValidFrom, DateTimeOffset? ValidTo)
{
    public bool IsEffectiveAt(DateTimeOffset instant) =>
        instant >= ValidFrom && (ValidTo is null || instant < ValidTo);
}

/// <summary>
/// Resolves a parameter for one device: most specific scope wins, effective dating
/// respected, later <c>ValidFrom</c> breaking ties.
///
/// Two properties matter and both come from the architecture rather than from taste.
///
/// It is a <em>pure function</em> over values the device already holds, so it needs no
/// network call and works with the link down - the same reason pricing carries rules
/// instead of resolved results.
///
/// Effective dating is part of the model, not of the cache. A parameter without a start
/// date takes effect when connectivity returns, which is the wrong moment: a promotion
/// meant for 8am must apply at 8am whether or not the store is online.
/// </summary>
public static class ParameterResolver
{
    public static bool TryResolve<T>(
        IEnumerable<ScopedValue<T>> candidates,
        Guid? regionId,
        StoreId store,
        DeviceId device,
        DateTimeOffset instant,
        out T? value)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        var winner = candidates
            .Where(c => c.IsEffectiveAt(instant))
            .Where(c => c.Scope.Covers(regionId, store, device))
            .OrderByDescending(c => (int)c.Scope.Level)
            .ThenByDescending(c => c.ValidFrom)
            .FirstOrDefault();

        if (winner is null)
        {
            value = default;
            return false;
        }

        value = winner.Value;
        return true;
    }
}
