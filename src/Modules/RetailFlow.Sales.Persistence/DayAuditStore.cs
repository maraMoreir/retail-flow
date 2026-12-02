using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Sales.Audit;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Sales.Persistence;

internal sealed class DayAuditStore(SalesDbContext db) : IDayAuditStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly Dictionary<DayAuditStatus, string> Statuses = new()
    {
        [DayAuditStatus.Matched] = "matched",
        [DayAuditStatus.Diverged] = "diverged",
    };

    private static readonly Dictionary<DayFindingKind, string> Kinds = new()
    {
        [DayFindingKind.MissingInCloud] = "missing_in_cloud",
        [DayFindingKind.UnknownToStore] = "unknown_to_store",
        [DayFindingKind.AmountMismatch] = "amount_mismatch",
    };

    public async Task<IReadOnlyList<AuditedSale>> CompletedSalesAsync(TenantId tenant, StoreId store, DateOnly businessDate, CancellationToken cancellationToken = default) =>
        await db.Sales.AsNoTracking()
            .IgnoreAutoIncludes()
            .Where(s => s.TenantId == tenant.Value && s.StoreId == store.Value && s.BusinessDate == businessDate && s.Status == "completed")
            .Select(s => new AuditedSale(s.Id, s.NetAmount))
            .ToListAsync(cancellationToken);

    public async Task SaveAsync(DayAudit audit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audit);
        var row = await db.DayAudits.SingleOrDefaultAsync(
            a => a.TenantId == audit.Tenant.Value && a.StoreId == audit.Store.Value && a.BusinessDate == audit.BusinessDate, cancellationToken);
        if (row is null)
        {
            row = new DayAuditRow { TenantId = audit.Tenant.Value, StoreId = audit.Store.Value, BusinessDate = audit.BusinessDate };
            db.DayAudits.Add(row);
        }

        row.StoreCount = audit.StoreCount;
        row.StoreTotal = audit.StoreTotal;
        row.CloudCount = audit.CloudCount;
        row.CloudTotal = audit.CloudTotal;
        row.Status = Statuses[audit.Status];
        row.Findings = JsonSerializer.Serialize(audit.Findings.Select(f => new FindingDocument(Kinds[f.Kind], f.SaleId, f.StoreTotal, f.CloudTotal)), Json);
        row.AuditedAt = audit.AuditedAt;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<DayAudit>> ListAsync(TenantId tenant, DateOnly from, DayAuditStatus? status, CancellationToken cancellationToken = default)
    {
        var code = status is { } s ? Statuses[s] : null;
        var rows = await db.DayAudits.AsNoTracking()
            .Where(a => a.TenantId == tenant.Value && a.BusinessDate >= from && (code == null || a.Status == code))
            .OrderByDescending(a => a.BusinessDate).ThenBy(a => a.StoreId)
            .ToListAsync(cancellationToken);
        return [.. rows.Select(ToAudit)];
    }

    private static DayAudit ToAudit(DayAuditRow row) => new(
        TenantId.From(row.TenantId), StoreId.From(row.StoreId), row.BusinessDate, row.StoreCount, row.StoreTotal, row.CloudCount, row.CloudTotal,
        [.. (JsonSerializer.Deserialize<List<FindingDocument>>(row.Findings, Json) ?? [])
            .Select(f => new DayFinding(Kinds.Single(k => k.Value == f.Kind).Key, f.SaleId, f.StoreTotal, f.CloudTotal))],
        row.AuditedAt);

    private sealed record FindingDocument(string Kind, Guid SaleId, decimal? StoreTotal, decimal? CloudTotal);
}
