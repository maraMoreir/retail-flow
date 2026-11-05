using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;

namespace RetailFlow.Fiscal.Issuance;

/// <summary>Builds and signs an NFC-e for a given emission mode and number - provided by the host.</summary>
public delegate Task<FiscalDocument> SignDocument(EmissionMode mode, long number);

/// <summary>
/// The NFC-e flow at the till (ADR-0006), with the decisions in one place:
/// <list type="bullet">
/// <item>authorized → print with the protocol;</item>
/// <item>service down (108/109), no answer, or the store already in contingency → issue a
/// copy with tpEmis=9 under the next number, print it, keep it for transmission; a
/// normal document that got no answer is superseded and left to reconciliation;</item>
/// <item>business rejection → stop: nothing is printed and someone must look.</item>
/// </list>
/// </summary>
public sealed class IssuanceService(ISefazClient sefaz, Func<Task<long>> nextNumber, Func<bool> inContingency, Action<bool> reportSefazOutcome)
{
    public sealed record Outcome(FiscalDocument Printed, FiscalDocument? Superseded);

    public async Task<Outcome> IssueAsync(SignDocument sign, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sign);

        if (inContingency())
        {
            return new Outcome(await sign(EmissionMode.OfflineContingency, await nextNumber()), null);
        }

        var normal = await sign(EmissionMode.Normal, await nextNumber());
        var answer = await sefaz.AuthorizeAsync(normal.SignedXml, batchId: normal.Key.Number, cancellationToken);
        normal.Apply(answer);
        reportSefazOutcome(answer.Reached && !SefazStatus.IsUnavailable(answer.StatusCode));

        if (normal.Status is FiscalDocumentStatus.Authorized or FiscalDocumentStatus.Rejected)
        {
            return new Outcome(normal, null);
        }

        if (answer.Reached && SefazStatus.IsDuplicate(answer.StatusCode))
        {
            normal.Reconcile(await sefaz.ConsultAsync(normal.Key, cancellationToken));
            if (normal.Status == FiscalDocumentStatus.Authorized) return new Outcome(normal, null);
        }

        // No usable answer: the customer is waiting, the store goes to contingency.
        var copy = await sign(EmissionMode.OfflineContingency, await nextNumber());
        normal.Supersede(copy.Key);
        return new Outcome(copy, normal);
    }

    /// <summary>Sends the contingency copies once SEFAZ is back, oldest first.</summary>
    public async Task TransmitAsync(IEnumerable<FiscalDocument> pending, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pending);
        foreach (var document in pending.Where(d => d.Status == FiscalDocumentStatus.PendingTransmission).OrderBy(d => d.IssuedAt))
        {
            var answer = await sefaz.AuthorizeAsync(document.SignedXml, document.Key.Number, cancellationToken);
            if (answer.Reached && SefazStatus.IsDuplicate(answer.StatusCode))
            {
                answer = await sefaz.ConsultAsync(document.Key, cancellationToken);
            }

            document.Apply(answer);
            if (!answer.Reached) break; // down again: keep the order, try later
        }
    }

    /// <summary>Consults every document whose fate SEFAZ has not told us yet.</summary>
    public async Task ReconcileAsync(IEnumerable<FiscalDocument> unknown, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(unknown);
        foreach (var document in unknown.Where(d => d.Status is FiscalDocumentStatus.Indeterminate or FiscalDocumentStatus.Superseded && d.FollowUp == FollowUp.None))
        {
            document.Reconcile(await sefaz.ConsultAsync(document.Key, cancellationToken));
        }
    }
}
