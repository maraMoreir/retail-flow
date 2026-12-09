using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.ErpIntegration.Strategies;

public delegate Task<Page<T>> PageSource<T>(string? watermark, CancellationToken cancellationToken);

/// <summary>Watermark per client and per entity, kept in the connector's own schema.</summary>
public interface IWatermarkStore
{
    Task<string?> GetAsync(TenantId client, SyncEntity entity, CancellationToken cancellationToken = default);

    Task SaveAsync(TenantId client, SyncEntity entity, string watermark, CancellationToken cancellationToken = default);
}

/// <summary>Where canonical data lands: the replica the POS reads. Never the source of truth.</summary>
public interface IReplicaSink<in T>
{
    Task UpsertAsync(TenantId client, IReadOnlyList<T> items, CancellationToken cancellationToken = default);

    /// <summary>Starts a full replacement; nothing is visible until <see cref="CompleteSnapshotAsync"/>.</summary>
    Task BeginSnapshotAsync(TenantId client, CancellationToken cancellationToken = default);

    /// <summary>Swaps the snapshot in. Rows the snapshot did not contain are gone.</summary>
    Task CompleteSnapshotAsync(TenantId client, CancellationToken cancellationToken = default);
}

public sealed record SyncOutcome(SyncEntity Entity, int Items, int Pages);
