namespace RetailFlow.DeviceManagement.Contracts;

public enum ContractVerdict
{
    Supported,

    /// <summary>Older than the window: answer 426 with the minimum version.</summary>
    UpgradeRequired,

    /// <summary>Newer than anything the cloud knows - a rollout ahead of the cloud.</summary>
    Unknown,

    /// <summary>The request did not declare a contract version at all.</summary>
    Missing,
}

/// <summary>
/// The edge-cloud contract versions the cloud accepts (ADR-0023). Each request declares
/// its contract version and its client version separately: the contract decides which
/// adapter translates it, the client version is only for diagnosis. The cloud keeps one
/// adapter per accepted contract and the domain knows a single model.
///
/// A store outside the window still has one way back: <c>GET /device/recovery</c>, which
/// is never versioned and never changes.
/// </summary>
public sealed record ContractWindow(int Minimum, int Current)
{
    public const string ContractHeader = "X-RetailFlow-Contract";
    public const string ClientHeader = "X-RetailFlow-Client";

    public ContractWindow Validate() =>
        Minimum < 1 || Current < Minimum
            ? throw new ArgumentOutOfRangeException(nameof(Minimum), $"Invalid window {Minimum}..{Current}.")
            : this;

    public ContractVerdict Evaluate(string? declared)
    {
        if (string.IsNullOrWhiteSpace(declared)) return ContractVerdict.Missing;
        if (!int.TryParse(declared, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var version))
            return ContractVerdict.Missing;

        if (version < Minimum) return ContractVerdict.UpgradeRequired;
        return version > Current ? ContractVerdict.Unknown : ContractVerdict.Supported;
    }
}
