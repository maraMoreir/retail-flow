namespace RetailFlow.Returns;

/// <summary>
/// Invariants of a return that belong to the domain, not to the till screen.
/// A return is its own aggregate, never a negative sale - see
/// docs/ADRs/ADR-0017-devolucao-troca-cancelamento.md.
/// </summary>
public static class ReturnPolicy
{
    /// <summary>
    /// Partial returns are the normal case. What is forbidden is returning more than was
    /// bought, which is how a "return of a return" would slip through.
    /// </summary>
    public static bool CanReturn(decimal sold, decimal alreadyReturned, decimal requested) =>
        requested > 0m && alreadyReturned >= 0m && alreadyReturned + requested <= sold;

    /// <summary>
    /// A defective item goes to quarantine, not back to sellable stock - otherwise the
    /// system lies about availability and the error surfaces at the counter.
    /// </summary>
    public static bool GoesToQuarantine(ReturnReason reason) => reason is ReturnReason.Defect;
}
