using RetailFlow.SharedKernel;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Cashier;

/// <summary>
/// Persistence port for cash sessions. Implemented outside the module
/// (RetailFlow.Cashier.Persistence), so the domain never references EF Core.
/// </summary>
public interface ICashSessionRepository : IRepository<CashSession, CashSessionId>
{
    /// <summary>
    /// The session currently open or closing on a register, if any. This is what a sale
    /// asks before ringing anything up. At most one exists - the database enforces it.
    /// </summary>
    Task<CashSession?> GetActiveAsync(StoreId store, RegisterId register, CancellationToken cancellationToken = default);
}
