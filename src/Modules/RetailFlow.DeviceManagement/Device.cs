using RetailFlow.DeviceManagement.Enrollment;
using RetailFlow.SharedKernel;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Results;

namespace RetailFlow.DeviceManagement;

public enum DeviceStatus
{
    Active,
    Revoked,
}

/// <summary>
/// A registered Store Edge. Identity belongs to the device, not to the store, so a
/// stolen machine is revoked without taking the store down (ADR-0026).
///
/// The cloud keeps only the public key. The key pair is generated on the device and the
/// private half never leaves it; short-lived access tokens are renewed by proving
/// possession of it.
/// </summary>
public sealed class Device : AggregateRoot<DeviceId>
{
    public StoreId Store { get; private set; }

    public string PublicKey { get; private set; } = string.Empty;

    public DeviceStatus Status { get; private set; }

    public DateTimeOffset EnrolledAt { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    private Device(DeviceId id) : base(id)
    {
    }

    public static Result<Device> Enroll(EnrollmentToken token, string publicKey, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(token);
        if (string.IsNullOrWhiteSpace(publicKey)) return Result.Failure<Device>(DeviceErrors.PublicKeyRequired);

        var redeemed = token.Redeem(now);
        if (redeemed.IsFailure) return Result.Failure<Device>(redeemed.Error);

        return Result.Success(new Device(DeviceId.From(Guid.CreateVersion7()))
        {
            Store = token.Store,
            PublicKey = publicKey.Trim(),
            Status = DeviceStatus.Active,
            EnrolledAt = now,
        });
    }

    public Result Revoke(DateTimeOffset now)
    {
        if (Status == DeviceStatus.Revoked) return Result.Failure(DeviceErrors.Revoked);

        Status = DeviceStatus.Revoked;
        RevokedAt = now;
        return Result.Success();
    }
}
