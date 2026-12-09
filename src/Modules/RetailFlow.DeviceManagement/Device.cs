using RetailFlow.DeviceManagement.Enrollment;
using RetailFlow.DeviceManagement.Fleet;
using RetailFlow.SharedKernel;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Results;

namespace RetailFlow.DeviceManagement;

public enum DeviceStatus
{
    Active,
    Revoked,
}

/// <summary>What a check-in noticed that someone should look at.</summary>
public sealed record CheckInFindings(bool CloneSuspected, bool WasSilent);

/// <summary>
/// A registered Store Edge. Identity belongs to the device, not to the store, so a
/// stolen machine is revoked without taking the store down (ADR-0026).
///
/// The cloud keeps only the public key. The key pair is generated on the device and the
/// private half never leaves it; short-lived access tokens are issued against a proof of
/// possession (<see cref="DeviceProof"/>). Revocation is one status - it takes effect at
/// the device's next attempt, without having to reach the machine - and keeps the history:
/// what the device synced before stays valid and attributed to it.
/// </summary>
public sealed class Device : AggregateRoot<DeviceId>
{
    /// <summary>Two origins inside this window for one DeviceId: a clone, or a stolen key.</summary>
    public static readonly TimeSpan CloneWindow = TimeSpan.FromMinutes(5);

    /// <summary>An active device silent this long: a closed store, or a diverted machine.</summary>
    public static readonly TimeSpan SilenceThreshold = TimeSpan.FromDays(3);

    public StoreId Store { get; private set; }

    public string PublicKey { get; private set; } = string.Empty;

    public DeviceStatus Status { get; private set; }

    public DateTimeOffset EnrolledAt { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    public Ring Ring { get; private set; } = Ring.Fleet;

    public string? CurrentVersion { get; private set; }

    public int? ContractVersion { get; private set; }

    public UpdateStatus UpdateStatus { get; private set; }

    public DateTimeOffset? LastSeen { get; private set; }

    public string? LastOrigin { get; private set; }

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

    /// <summary>Rebuilds a stored device; no rule is re-run.</summary>
    public static Device Restore(
        DeviceId id, StoreId store, string publicKey, DeviceStatus status, DateTimeOffset enrolledAt, DateTimeOffset? revokedAt, Ring ring,
        string? currentVersion, int? contractVersion, UpdateStatus updateStatus, DateTimeOffset? lastSeen, string? lastOrigin) => new(id)
    {
        Store = store,
        PublicKey = publicKey,
        Status = status,
        EnrolledAt = enrolledAt,
        RevokedAt = revokedAt,
        Ring = ring,
        CurrentVersion = currentVersion,
        ContractVersion = contractVersion,
        UpdateStatus = updateStatus,
        LastSeen = lastSeen,
        LastOrigin = lastOrigin,
    };

    public Result Revoke(DateTimeOffset now)
    {
        if (Status == DeviceStatus.Revoked) return Result.Failure(DeviceErrors.Revoked);

        Status = DeviceStatus.Revoked;
        RevokedAt = now;
        return Result.Success();
    }

    public void PlaceIn(Ring ring) => Ring = ring;

    /// <summary>
    /// The device reports in: version, contract and where it came from. Notices a second
    /// origin inside the clone window and a device back from a long silence.
    /// </summary>
    public Result<CheckInFindings> CheckIn(string version, int contractVersion, UpdateStatus updateStatus, string origin, DateTimeOffset now)
    {
        if (Status == DeviceStatus.Revoked) return Result.Failure<CheckInFindings>(DeviceErrors.Revoked);

        var clone = LastOrigin is not null && LastSeen is { } seen && LastOrigin != origin && now - seen < CloneWindow;
        var silent = LastSeen is { } last && now - last > SilenceThreshold;

        CurrentVersion = version;
        ContractVersion = contractVersion;
        UpdateStatus = updateStatus;
        LastSeen = now;
        LastOrigin = origin;
        return new CheckInFindings(clone, silent);
    }

    public bool IsSilent(DateTimeOffset now) => Status == DeviceStatus.Active && (LastSeen is null ? now - EnrolledAt : now - LastSeen.Value) > SilenceThreshold;
}
