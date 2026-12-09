using RetailFlow.Sales.Audit;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.UnitTests.Modules;

public class DayAuditTests
{
    private static readonly TenantId Tenant = TenantId.From(Guid.CreateVersion7());
    private static readonly StoreId Store = StoreId.From(Guid.CreateVersion7());
    private static readonly DateOnly Day = new(2026, 11, 14);
    private static readonly DateTimeOffset At = new(2026, 11, 15, 9, 0, 0, TimeSpan.Zero);

    private static DayAudit Compare(AuditedSale[] atStore, AuditedSale[] inCloud) =>
        DayAudit.Compare(Tenant, Store, Day, atStore, inCloud, At);

    [Fact]
    public void TheSameSales_ToTheCent_Match()
    {
        var (a, b) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        var audit = Compare([new(a, 23.88m), new(b, 12.90m)], [new(b, 12.90m), new(a, 23.88m)]);

        Assert.Equal(DayAuditStatus.Matched, audit.Status);
        Assert.Equal((2, 36.78m, 2, 36.78m), (audit.StoreCount, audit.StoreTotal, audit.CloudCount, audit.CloudTotal));
    }

    [Fact]
    public void ASaleTheCloudNeverRecorded_IsMissingInTheCloud()
    {
        var (kept, refused) = (Guid.CreateVersion7(), Guid.CreateVersion7());

        var audit = Compare([new(kept, 10m), new(refused, 5m)], [new(kept, 10m)]);

        Assert.Equal(DayAuditStatus.Diverged, audit.Status);
        Assert.Equal([new DayFinding(DayFindingKind.MissingInCloud, refused, 5m, null)], audit.Findings);
    }

    [Fact]
    public void EveryKindOfDifference_IsAFindingOfItsOwn_NeverNettedOut()
    {
        var (changed, onlyInCloud, missing) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());

        // The totals agree (15 = 15): only sale by sale do the three differences show.
        var audit = Compare([new(changed, 10m), new(missing, 5m)], [new(changed, 12m), new(onlyInCloud, 3m)]);

        Assert.Equal(audit.StoreTotal, audit.CloudTotal);
        Assert.Equal(3, audit.Findings.Count);
        Assert.Contains(new DayFinding(DayFindingKind.AmountMismatch, changed, 10m, 12m), audit.Findings);
        Assert.Contains(new DayFinding(DayFindingKind.MissingInCloud, missing, 5m, null), audit.Findings);
        Assert.Contains(new DayFinding(DayFindingKind.UnknownToStore, onlyInCloud, null, 3m), audit.Findings);
    }
}
