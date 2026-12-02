using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Sales.Audit;

/// <summary>One completed sale of the day, as one side knows it: its id and what it came to.</summary>
public sealed record AuditedSale(Guid SaleId, decimal Total);

public enum DayAuditStatus
{
    /// <summary>The store and the cloud agree, sale by sale and to the cent.</summary>
    Matched,

    /// <summary>At least one finding: someone has to look.</summary>
    Diverged,
}

public enum DayFindingKind
{
    /// <summary>The store sold it and the cloud never recorded it - typically a message the cloud refused and the store set aside.</summary>
    MissingInCloud,

    /// <summary>The cloud has it under this store and day, and the store's manifest does not.</summary>
    UnknownToStore,

    /// <summary>Both have it, for different amounts.</summary>
    AmountMismatch,
}

public sealed record DayFinding(DayFindingKind Kind, Guid SaleId, decimal? StoreTotal, decimal? CloudTotal);

/// <summary>
/// The end-of-day check behind the trickle (Fase 7). Sales go to the cloud one by one as
/// they happen, and each gets a verdict; a sale the cloud refuses for a business reason is
/// set aside by the store so it does not block the queue - and from then on, nothing but a
/// person notices it is missing. When the store's day is over it sends what it sold; the
/// cloud compares that with what it recorded, sale by sale, and keeps the result. It does
/// not fix anything: a difference is a finding with a store and a date, never a silent
/// correction (the same rule as the cash count, ADR-0018).
/// </summary>
public sealed record DayAudit(
    TenantId Tenant,
    StoreId Store,
    DateOnly BusinessDate,
    int StoreCount,
    decimal StoreTotal,
    int CloudCount,
    decimal CloudTotal,
    IReadOnlyList<DayFinding> Findings,
    DateTimeOffset AuditedAt)
{
    public DayAuditStatus Status => Findings.Count == 0 ? DayAuditStatus.Matched : DayAuditStatus.Diverged;

    public static DayAudit Compare(
        TenantId tenant, StoreId store, DateOnly businessDate, IReadOnlyCollection<AuditedSale> atStore, IReadOnlyCollection<AuditedSale> inCloud, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(atStore);
        ArgumentNullException.ThrowIfNull(inCloud);
        var cloud = inCloud.ToDictionary(s => s.SaleId, s => s.Total);
        var storeSide = atStore.ToDictionary(s => s.SaleId, s => s.Total);

        var findings = new List<DayFinding>();
        foreach (var (id, total) in storeSide.OrderBy(s => s.Key))
        {
            if (!cloud.TryGetValue(id, out var recorded)) findings.Add(new DayFinding(DayFindingKind.MissingInCloud, id, total, null));
            else if (recorded != total) findings.Add(new DayFinding(DayFindingKind.AmountMismatch, id, total, recorded));
        }

        findings.AddRange(cloud.Where(c => !storeSide.ContainsKey(c.Key)).OrderBy(c => c.Key)
            .Select(c => new DayFinding(DayFindingKind.UnknownToStore, c.Key, null, c.Value)));

        return new DayAudit(
            tenant, store, businessDate, storeSide.Count, storeSide.Values.Sum(), cloud.Count, cloud.Values.Sum(), findings, at);
    }
}

/// <summary>The cloud's side of the audit: what it recorded for a store's day, and where the results are kept.</summary>
public interface IDayAuditStore
{
    Task<IReadOnlyList<AuditedSale>> CompletedSalesAsync(TenantId tenant, StoreId store, DateOnly businessDate, CancellationToken cancellationToken = default);

    /// <summary>One result per store and day: a manifest sent again replaces the earlier result.</summary>
    Task SaveAsync(DayAudit audit, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DayAudit>> ListAsync(TenantId tenant, DateOnly from, DayAuditStatus? status, CancellationToken cancellationToken = default);
}
