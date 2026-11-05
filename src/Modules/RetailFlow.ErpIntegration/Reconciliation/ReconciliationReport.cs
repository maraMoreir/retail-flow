using RetailFlow.ErpIntegration.Divergences;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.ErpIntegration.Reconciliation;

/// <summary>
/// The daily confrontation: what the POS sold on a business date against what the ERP
/// registered for it. Trickle publishing is fast but can lose the odd record; this is
/// the net under it. Anything that does not match becomes a divergence with an owner.
/// </summary>
public sealed record ReconciliationReport(
    TenantId Client,
    BusinessDate BusinessDate,
    int SoldByPdv,
    int RegisteredByErp,
    IReadOnlyList<Guid> MissingInErp,
    IReadOnlyList<Guid> UnknownToPdv)
{
    public bool Balanced => MissingInErp.Count == 0 && UnknownToPdv.Count == 0;

    public static ReconciliationReport Compare(
        TenantId client, BusinessDate businessDate, IEnumerable<Guid> soldByPdv, IEnumerable<Guid> registeredByErp)
    {
        var pdv = soldByPdv.ToHashSet();
        var erp = registeredByErp.ToHashSet();
        return new ReconciliationReport(
            client,
            businessDate,
            pdv.Count,
            erp.Count,
            [.. pdv.Except(erp).Order()],
            [.. erp.Except(pdv).Order()]);
    }

    public IReadOnlyList<Divergence> ToDivergences(string owner, DateTimeOffset now)
    {
        var due = now + Divergence.DefaultDeadline;
        return
        [
            .. MissingInErp.Select(id => new Divergence(
                Guid.CreateVersion7(), Client, DivergenceKind.MissingInErp, id.ToString(),
                $"Sold by the POS on {BusinessDate}, not registered by the ERP", owner, due)),
            .. UnknownToPdv.Select(id => new Divergence(
                Guid.CreateVersion7(), Client, DivergenceKind.UnknownToPdv, id.ToString(),
                $"Registered by the ERP for {BusinessDate}, never sold by the POS", owner, due)),
        ];
    }
}
