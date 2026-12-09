using System.Security.Cryptography;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Results;

namespace RetailFlow.DeviceManagement.Enrollment;

/// <summary>
/// What the Admin hands to whoever installs a Store Edge: single use, short-lived and
/// bound to one store (ADR-0026). It proves "someone with Admin rights expected a device
/// in this store now" - nothing more, so it is worthless once redeemed or expired.
/// </summary>
public sealed class EnrollmentToken
{
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(2);

    public string Value { get; }

    public StoreId Store { get; }

    public DateTimeOffset ExpiresAt { get; }

    public DateTimeOffset? RedeemedAt { get; private set; }

    private EnrollmentToken(string value, StoreId store, DateTimeOffset expiresAt)
    {
        Value = value;
        Store = store;
        ExpiresAt = expiresAt;
    }

    public static EnrollmentToken Issue(StoreId store, DateTimeOffset now, TimeSpan? lifetime = null) => new(
        Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
        store,
        now + (lifetime ?? DefaultLifetime));

    public Result Redeem(DateTimeOffset now)
    {
        if (RedeemedAt is not null) return Result.Failure(DeviceErrors.TokenAlreadyUsed);
        if (now >= ExpiresAt) return Result.Failure(DeviceErrors.TokenExpired);

        RedeemedAt = now;
        return Result.Success();
    }
}
