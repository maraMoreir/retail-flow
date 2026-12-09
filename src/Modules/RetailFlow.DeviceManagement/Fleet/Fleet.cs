namespace RetailFlow.DeviceManagement.Fleet;

/// <summary>Deployment rings (ADR-0025). Promotion between them is the cloud's decision, never the Edge's.</summary>
public enum Ring
{
    Internal = 0,
    Pilot = 1,
    Early = 2,
    Fleet = 3,
}

public enum UpdateStatus
{
    Idle,
    Pending,
    Downloading,
    Staged,
    Failed,
    RolledBack,
}

/// <summary>A signed release the fleet can be moved to.</summary>
public sealed record Release(string Version, Uri PackageUrl, string Sha256, string Signature);

/// <summary>Where a release stands in the rollout: which ring has it and since when.</summary>
public sealed record Rollout(Release Release, Ring Ring, DateTimeOffset RingSince);

/// <summary>How the devices in the rollout's ring did with it.</summary>
public sealed record RingHealth(int Devices, int Updated, int Failed);

/// <summary>
/// The promotion rule (ADR-0025): a release moves to the next ring only after the minimum
/// dwell in the current one, with every device of that ring reporting in on it, and with
/// failures under the threshold. A bad release stops at the ring that found it - one ring
/// of stores, not 500.
/// </summary>
public static class RolloutPolicy
{
    public const decimal MaxFailureRate = 0.02m;

    public static TimeSpan MinimumDwell(Ring ring) => ring switch
    {
        Ring.Internal => TimeSpan.FromDays(1),
        Ring.Pilot => TimeSpan.FromDays(3),
        Ring.Early => TimeSpan.FromDays(3),
        _ => TimeSpan.Zero,
    };

    /// <summary>Which ring a store falls into: pilots by agreement, ~10% by a stable hash, the rest last.</summary>
    public static Ring RingFor(Guid deviceId, bool internalDevice, bool pilotStore)
    {
        if (internalDevice) return Ring.Internal;
        if (pilotStore) return Ring.Pilot;
        var bucket = BitConverter.ToUInt32(deviceId.ToByteArray(), 0) % 100;
        return bucket < 10 ? Ring.Early : Ring.Fleet;
    }

    public static (bool Promote, string Why) CanPromote(Rollout rollout, RingHealth health, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(rollout);
        ArgumentNullException.ThrowIfNull(health);
        if (rollout.Ring == Ring.Fleet) return (false, "already on the whole fleet");

        var dwell = MinimumDwell(rollout.Ring);
        if (now - rollout.RingSince < dwell) return (false, $"ring {rollout.Ring} needs {dwell.TotalDays:0} day(s) before promotion");
        if (health.Devices > 0 && health.Updated + health.Failed < health.Devices) return (false, "not every device in the ring has reported on this release");

        var rate = health.Devices == 0 ? 0m : (decimal)health.Failed / health.Devices;
        return rate > MaxFailureRate
            ? (false, $"{rate:P1} of the ring failed the update - the rollout stops here")
            : (true, "ok");
    }
}

public enum CertificateStage
{
    Valid,

    /// <summary>60 days: buy the renewal.</summary>
    BuyRenewal,

    /// <summary>30 days: the new certificate goes out next to the old one.</summary>
    Distribute,

    /// <summary>15 days: escalate, list the stores not rotated by name.</summary>
    Escalate,

    /// <summary>Expired: the store cannot sign, so it cannot issue - not even in contingency.</summary>
    Expired,
}

/// <summary>
/// The A1's calendar (ADR-0019). Expiry is not degradation, it is a stop: contingency signs
/// too, so an expired certificate means a store that cannot sell. Hence the alerts start
/// two months out.
/// </summary>
public static class CertificateLifecycle
{
    public static CertificateStage Assess(DateTimeOffset notAfter, DateTimeOffset now)
    {
        var left = notAfter - now;
        if (left <= TimeSpan.Zero) return CertificateStage.Expired;
        if (left <= TimeSpan.FromDays(15)) return CertificateStage.Escalate;
        if (left <= TimeSpan.FromDays(30)) return CertificateStage.Distribute;
        return left <= TimeSpan.FromDays(60) ? CertificateStage.BuyRenewal : CertificateStage.Valid;
    }
}
