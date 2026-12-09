namespace RetailFlow.Customers;

/// <summary>A retained category in an erasure answer, with the reason it stays.</summary>
public sealed record RetainedData(PersonalDataCategory Category, LegalBasis Basis, string Retention, string LegalReference);

/// <summary>
/// The answer to "erase my data" (LGPD art. 18, VI): what was erased, what was kept and on
/// which legal ground. Built from <see cref="RetentionPolicy"/>, so it states the rule the
/// system actually applies. The ERP is the customer's system of record and is named as
/// such: erasing there is the retailer's own act, which this answer says.
/// </summary>
public sealed record ErasureAnswer(
    Guid ErasureId,
    DateTimeOffset At,
    bool FoundInReplica,
    IReadOnlyList<PersonalDataCategory> Erased,
    IReadOnlyList<RetainedData> Retained,
    string SystemOfRecord)
{
    public static ErasureAnswer For(Guid erasureId, bool foundInReplica, DateTimeOffset at) => new(
        erasureId,
        at,
        foundInReplica,
        [.. RetentionPolicy.Rules.Where(r => r.ErasedOnRequest).Select(r => r.Category)],
        [.. RetentionPolicy.Rules.Where(r => !r.ErasedOnRequest)
            .Select(r => new RetainedData(r.Category, r.Basis, r.Retention, r.Reference.ToString()))],
        "The ERP keeps the customer's master record; erase it there too, or the next sync is refused here and nothing more.");
}
