using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;

namespace RetailFlow.Fiscal.Issuance;

public enum FiscalDocumentStatus
{
    /// <summary>Signed, not yet answered.</summary>
    AwaitingAuthorization,

    /// <summary>cStat 100/150: the receipt can print with its protocol.</summary>
    Authorized,

    /// <summary>A business rejection: someone has to look at it.</summary>
    Rejected,

    /// <summary>Sent and unanswered (timeout, reset). SEFAZ may or may not have it.</summary>
    Indeterminate,

    /// <summary>Issued in offline contingency (tpEmis=9), printed, waiting for transmission.</summary>
    PendingTransmission,

    /// <summary>
    /// Superseded by its contingency copy while indeterminate. If SEFAZ turns out to have
    /// authorized it, it must be cancelled; if not, its number must be inutilized.
    /// </summary>
    Superseded,

    Cancelled,

    /// <summary>The number was formally burnt.</summary>
    Inutilized,
}

/// <summary>What reconciliation found the superseded original needs.</summary>
public enum FollowUp
{
    None,
    Cancel,
    Inutilize,
}

/// <summary>
/// The fiscal life of one number. Every transition is driven by what SEFAZ actually said,
/// and the dangerous one - "we don't know" - has its own state instead of being treated
/// as a failure that can be retried blind (ADR-0006).
/// </summary>
public sealed class FiscalDocument
{
    public AccessKey Key { get; }

    public Guid SaleId { get; }

    public DateTimeOffset IssuedAt { get; }

    public string SignedXml { get; }

    public FiscalDocumentStatus Status { get; private set; }

    public string? Protocol { get; private set; }

    public int? LastStatusCode { get; private set; }

    public string? LastReason { get; private set; }

    public FollowUp FollowUp { get; private set; }

    /// <summary>The contingency copy that replaced this one, if any.</summary>
    public AccessKey? SupersededBy { get; private set; }

    public FiscalDocument(AccessKey key, Guid saleId, DateTimeOffset issuedAt, string signedXml)
    {
        Key = key;
        SaleId = saleId;
        IssuedAt = issuedAt;
        SignedXml = signedXml;
        Status = key.Mode == EmissionMode.OfflineContingency ? FiscalDocumentStatus.PendingTransmission : FiscalDocumentStatus.AwaitingAuthorization;
    }

    /// <summary>Rebuilds a stored document as it was - no transition is re-run.</summary>
    public static FiscalDocument Restore(
        AccessKey key, Guid saleId, DateTimeOffset issuedAt, string signedXml, FiscalDocumentStatus status, FollowUp followUp,
        string? protocol, AccessKey? supersededBy, int? lastStatusCode, string? lastReason) => new(key, saleId, issuedAt, signedXml)
    {
        Status = status,
        FollowUp = followUp,
        Protocol = protocol,
        SupersededBy = supersededBy,
        LastStatusCode = lastStatusCode,
        LastReason = lastReason,
    };

    public bool IsContingency => Key.Mode == EmissionMode.OfflineContingency;

    /// <summary>Applies the answer to an authorization attempt.</summary>
    public void Apply(SefazAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        LastStatusCode = answer.StatusCode;
        LastReason = answer.Reason;

        if (!answer.Reached)
        {
            // Contingency copies were never "maybe at SEFAZ" - they stay pending; a normal
            // one becomes indeterminate.
            if (!IsContingency) Status = FiscalDocumentStatus.Indeterminate;
            return;
        }

        if (answer.Authorized)
        {
            Status = FiscalDocumentStatus.Authorized;
            Protocol = answer.Protocol;
        }
        else if (SefazStatus.IsUnavailable(answer.StatusCode))
        {
            // The service said it is down: it did not take the document.
            if (!IsContingency) Status = FiscalDocumentStatus.AwaitingAuthorization;
        }
        else if (!SefazStatus.IsDuplicate(answer.StatusCode))
        {
            Status = FiscalDocumentStatus.Rejected;
        }
        // A duplicate is resolved by consulting the key, never by this answer.
    }

    /// <summary>Replaced by a contingency copy under another number while its fate is unknown.</summary>
    public void Supersede(AccessKey contingencyCopy)
    {
        if (Status is not (FiscalDocumentStatus.Indeterminate or FiscalDocumentStatus.AwaitingAuthorization))
        {
            throw new InvalidOperationException($"A {Status} document cannot be superseded.");
        }

        Status = FiscalDocumentStatus.Superseded;
        SupersededBy = contingencyCopy;
    }

    /// <summary>Applies the answer to "consult the key" (ADR-0006).</summary>
    public void Reconcile(SefazAnswer consulted)
    {
        ArgumentNullException.ThrowIfNull(consulted);
        if (!consulted.Reached) return; // still unknown: try again later

        LastStatusCode = consulted.StatusCode;
        LastReason = consulted.Reason;
        var atSefaz = consulted.Authorized;

        if (Status == FiscalDocumentStatus.Superseded)
        {
            // The sale is already covered by its contingency copy: whatever SEFAZ holds of
            // this one must be undone - cancelled if authorized, its number burnt if not.
            if (atSefaz) Protocol = consulted.Protocol;
            FollowUp = atSefaz ? FollowUp.Cancel : consulted.StatusCode == SefazStatus.NotFound ? FollowUp.Inutilize : FollowUp;
            return;
        }

        if (atSefaz)
        {
            Status = FiscalDocumentStatus.Authorized;
            Protocol = consulted.Protocol;
        }
        else if (consulted.StatusCode == SefazStatus.NotFound)
        {
            Status = FiscalDocumentStatus.AwaitingAuthorization; // never arrived: safe to send again, same key
        }
    }

    public void MarkCancelled(string protocol)
    {
        if (Status is not (FiscalDocumentStatus.Authorized or FiscalDocumentStatus.Superseded))
        {
            throw new InvalidOperationException($"A {Status} document cannot be cancelled.");
        }

        Status = FiscalDocumentStatus.Cancelled;
        LastReason = "cancelled, protocol " + protocol;
        FollowUp = FollowUp.None;
    }

    public void MarkInutilized()
    {
        Status = FiscalDocumentStatus.Inutilized;
        FollowUp = FollowUp.None;
    }

    /// <summary>A contingency copy past the state's transmission deadline needs attention.</summary>
    public bool IsOverdue(DateTimeOffset now, FiscalDeadlines deadlines) =>
        Status == FiscalDocumentStatus.PendingTransmission && now - IssuedAt > (deadlines ?? FiscalDeadlines.Default).ContingencyTransmission;

    public bool CanStillBeCancelled(DateTimeOffset now, FiscalDeadlines deadlines) =>
        Status == FiscalDocumentStatus.Authorized && now - IssuedAt <= (deadlines ?? FiscalDeadlines.Default).CancellationWindow;
}
