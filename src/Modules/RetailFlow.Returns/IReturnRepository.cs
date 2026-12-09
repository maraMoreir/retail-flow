using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Returns;

/// <summary>
/// Port for storing returns. Returns of the same sale are serialised: the history is read
/// under a lock held until the transaction ends, so two counters returning the last unit of
/// the same line at the same moment cannot both succeed.
/// </summary>
public interface IReturnRepository
{
    /// <summary>Takes the per-sale lock (until commit) and reads what completed returns already took.</summary>
    Task<ReturnHistory> LockHistoryAsync(TenantId tenant, Guid saleId, CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(TenantId tenant, ReturnId id, CancellationToken cancellationToken = default);

    Task AddAsync(Return completed, BusinessDate businessDate, Guid sessionId, CancellationToken cancellationToken = default);
}
