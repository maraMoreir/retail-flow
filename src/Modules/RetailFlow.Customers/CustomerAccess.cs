namespace RetailFlow.Customers;

/// <summary>Why someone touched a customer's personal data - the "por quê" of ADR-0027's audit.</summary>
public enum AccessPurpose
{
    /// <summary>A till identifying the customer on a sale.</summary>
    SaleIdentification,

    /// <summary>An administrator answering an erasure request.</summary>
    Erasure,

    /// <summary>An administrator reviewing who accessed the data (a data-subject request, an incident).</summary>
    AccessReview,
}

/// <summary>
/// One access to a customer's personal data: who, from where, when, why, and whether
/// anything was found. Keyed by the document's fingerprint, so the audit trail can answer
/// "who looked this CPF up" without itself becoming a second copy of the CPFs.
/// </summary>
public sealed record CustomerAccess(
    Guid Id,
    string Fingerprint,
    Guid? CustomerId,
    string Actor,
    Guid? StoreId,
    AccessPurpose Purpose,
    bool Found,
    DateTimeOffset At);

/// <summary>A customer as a till may see it: enough to put a name on the receipt, nothing more.</summary>
public sealed record CustomerCard(Guid CustomerId, string Code, string Name);
