using Microsoft.EntityFrameworkCore;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Cashier.Persistence;

internal sealed class CashSessionRepository(CashierDbContext db) : ICashSessionRepository
{
    public Task<CashSession?> GetByIdAsync(CashSessionId id, CancellationToken cancellationToken = default) =>
        db.Sessions.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);

    public Task<CashSession?> GetActiveAsync(StoreId store, RegisterId register, CancellationToken cancellationToken = default) =>
        db.Sessions.SingleOrDefaultAsync(
            s => s.Store == store && s.Register == register
                 && (s.Status == CashSessionStatus.Open || s.Status == CashSessionStatus.Closing),
            cancellationToken);

    public async Task AddAsync(CashSession aggregate, CancellationToken cancellationToken = default) =>
        await db.Sessions.AddAsync(aggregate, cancellationToken);
}
