using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.ErpIntegration.Mapping;

/// <summary>
/// De-Para: translates an ERP code into the internal id, per client and per entity. The
/// internal id is ours and never changes; the ERP code is the client's and might.
/// </summary>
public interface IMappingStore
{
    Task<Guid?> ResolveAsync(TenantId client, SyncEntity entity, string erpCode, CancellationToken cancellationToken = default);

    /// <summary>Returns the existing id, or mints and records a new one.</summary>
    Task<Guid> GetOrCreateAsync(TenantId client, SyncEntity entity, string erpCode, CancellationToken cancellationToken = default);
}
