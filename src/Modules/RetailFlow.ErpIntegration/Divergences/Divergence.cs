using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.ErpIntegration.Divergences;

public enum DivergenceKind
{
    /// <summary>The ERP refused something the POS sent.</summary>
    RejectedByErp,

    /// <summary>The POS sold it; the ERP has no record of it.</summary>
    MissingInErp,

    /// <summary>The ERP has it; the POS never sold it.</summary>
    UnknownToPdv,
}

/// <summary>
/// Everything the ERP rejected or that did not match in reconciliation - with an owner
/// and a deadline, because a divergence nobody owns is a divergence nobody fixes.
/// </summary>
public sealed record Divergence(
    Guid Id,
    TenantId Client,
    DivergenceKind Kind,
    string Reference,
    string Detail,
    string Owner,
    DateTimeOffset DueAt)
{
    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromDays(2);
}

[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1711", Justification = "Named after the C4 component, Divergence Queue.")]
public interface IDivergenceQueue
{
    Task EnqueueAsync(IReadOnlyList<Divergence> divergences, CancellationToken cancellationToken = default);
}
