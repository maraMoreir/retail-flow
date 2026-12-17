using Microsoft.EntityFrameworkCore;
using RetailFlow.Platform.Persistence;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Returns.Persistence;

internal sealed class ReturnRepository(ReturnsDbContext db) : IReturnRepository
{
    private static readonly Dictionary<ReturnReason, string> Reasons = new()
    {
        [ReturnReason.Defect] = "defect",
        [ReturnReason.Regret] = "regret",
        [ReturnReason.Divergence] = "divergence",
        [ReturnReason.Warranty] = "warranty",
    };

    public async Task<IReadOnlyList<ReturnOrigin>> OriginsAsync(TenantId tenant, IReadOnlyCollection<Guid> returnIds, CancellationToken cancellationToken = default) =>
        await db.Returns.AsNoTracking()
            .Where(r => r.TenantId == tenant.Value && returnIds.Contains(r.Id))
            .Select(r => new ReturnOrigin(r.Id, r.StoreId, r.SaleId))
            .ToListAsync(cancellationToken);

    public async Task<ReturnHistory> LockHistoryAsync(TenantId tenant, Guid saleId, CancellationToken cancellationToken = default)
    {
        // A transaction-scoped advisory lock keyed by the sale: released on commit or
        // rollback, so a crashed request never leaves the sale locked.
        await db.Database.ExecuteSqlAsync($"select pg_advisory_xact_lock(hashtextextended({saleId.ToString()}, 0))", cancellationToken);

        var completed = db.Returns.AsNoTracking().Where(r => r.TenantId == tenant.Value && r.SaleId == saleId && r.Status == "completed");
        var returned = await completed.SelectMany(r => r.Items)
            .GroupBy(i => i.SaleLine)
            .Select(g => new { Line = g.Key, Quantity = g.Sum(i => i.Quantity) })
            .ToDictionaryAsync(g => g.Line, g => g.Quantity, cancellationToken);
        var refunded = await completed.SelectMany(r => r.Refunds)
            .GroupBy(r => r.PaymentIndex)
            .Select(g => new { Payment = g.Key, Amount = g.Sum(r => r.Amount) })
            .ToDictionaryAsync(g => g.Payment, g => g.Amount, cancellationToken);
        return new ReturnHistory(returned, refunded);
    }

    public Task<bool> ExistsAsync(TenantId tenant, ReturnId id, CancellationToken cancellationToken = default) =>
        db.Returns.AnyAsync(r => r.TenantId == tenant.Value && r.Id == id.Value, cancellationToken);

    public async Task AddAsync(Return completed, BusinessDate businessDate, Guid sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completed);
        if (completed.Status != ReturnStatus.Completed) throw new InvalidOperationException("Only a completed return is stored.");

        var tenant = completed.Tenant.Value;
        await db.Returns.AddAsync(new ReturnRow
        {
            TenantId = tenant,
            Id = completed.Id.Value,
            StoreId = completed.Store.Value,
            BusinessDate = businessDate.Value,
            SaleId = completed.SaleId,
            SessionId = sessionId,
            SaleKey = completed.SaleKey.ToString(),
            ExchangeId = completed.ExchangeId,
            OperatorId = completed.OperatorId,
            ApprovedBy = completed.ApprovedBy,
            Status = "completed",
            Currency = completed.Currency.ToString(),
            Total = completed.Total.Amount,
            OpenedAt = completed.OpenedAt,
            CompletedAt = completed.CompletedAt,
            Items = [.. completed.Items.Select((i, n) => new ReturnItemRow
            {
                TenantId = tenant,
                ReturnId = completed.Id.Value,
                ItemNumber = n + 1,
                BusinessDate = businessDate.Value,
                SaleLine = i.SaleLine,
                ProductCode = i.Product.Value,
                Quantity = i.Quantity.Value,
                Reason = Reasons[i.Reason],
                ToQuarantine = i.ToQuarantine,
                Refund = i.Refund.Amount,
            })],
            Refunds = [.. completed.RefundPlan().Select(r => new ReturnRefundRow
            {
                TenantId = tenant,
                ReturnId = completed.Id.Value,
                PaymentIndex = r.PaymentIndex,
                BusinessDate = businessDate.Value,
                Method = StoredCodes.PaymentMethods[r.Method],
                Amount = r.Amount.Amount,
            })],
        }, cancellationToken);
    }
}
