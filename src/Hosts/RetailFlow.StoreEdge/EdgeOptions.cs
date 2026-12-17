using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.StoreEdge;

internal sealed class EdgeOptions
{
    public const string SectionName = "Edge";

    /// <summary>The local SQLite file (C4 "Banco local").</summary>
    public string DatabasePath { get; init; } = "retailflow-edge.db";

    /// <summary>
    /// SQLCipher key. In a store it is empty here: the key lives in <see cref="DatabaseKeyPath"/>,
    /// sealed with DPAPI on Windows (ADR-0039). A value here is for development, or a
    /// container that mounts it as a secret file.
    /// </summary>
    public string DatabaseKey { get; init; } = string.Empty;

    /// <summary>Where the sealed key lives; empty means next to the database, as <c>&lt;database&gt;.key</c>.</summary>
    public string DatabaseKeyPath { get; init; } = string.Empty;

    /// <summary>The cloud's API Gateway. The edge talks to nothing else in the cloud.</summary>
    public Uri GatewayUrl { get; init; } = new("http://localhost:5100/");

    /// <summary>Edge-cloud contract version this build speaks (ADR-0023).</summary>
    public int ContractVersion { get; init; } = 1;

    public int SyncIntervalSeconds { get; init; } = 5;

    public int SyncBatchSize { get; init; } = 50;

    /// <summary>Lease more NFC-e numbers when fewer than this remain.</summary>
    public int NumberRangeLowWater { get; init; } = 200;

    public int NumberRangeBlock { get; init; } = 1000;

    public Guid TenantId { get; init; } = Guid.Parse("0196a1d4-0000-7000-8000-000000000001");

    public Guid StoreId { get; init; }

    public Guid DeviceId { get; init; }

    public TenantId Tenant => RetailFlow.SharedKernel.Identity.TenantId.From(TenantId);

    public StoreId Store => RetailFlow.SharedKernel.Identity.StoreId.From(StoreId);

    public DeviceId Device => RetailFlow.SharedKernel.Identity.DeviceId.From(DeviceId);

    /// <summary>The acquirer's floor limit for offline card acceptance.</summary>
    public decimal TefFloorLimit { get; init; }

    /// <summary>
    /// The largest difference per payment method a cash count may close with unexplained;
    /// above it a justification is required and stays on record (ADR-0018).
    /// </summary>
    public decimal CashTolerance { get; init; } = 5m;

    /// <summary>
    /// A till from a past business day open this long is closed automatically, without a
    /// count (ADR-0018). Long enough for a shift that runs past midnight; short enough that
    /// the next morning's shift and the day's manifest are not held up.
    /// </summary>
    public int AutoCloseAfterHours { get; init; } = 20;

    /// <summary>How long a till waits on the cloud to identify a customer before falling back to the cache.</summary>
    public TimeSpan CustomerLookupTimeout { get; init; } = TimeSpan.FromSeconds(2);
}
