using RetailFlow.SharedKernel.Legal;

namespace RetailFlow.Customers;

/// <summary>Where a customer's personal data lives, sorted by the regime it falls under (ADR-0027).</summary>
public enum PersonalDataCategory
{
    /// <summary>The cloud's customer replica: CPF fingerprint, ERP code, name.</summary>
    CustomerReplica,

    /// <summary>Store Edge caches of a looked-up customer.</summary>
    StoreCache,

    /// <summary>The NF-e/NFC-e XML carrying the consumer's CPF.</summary>
    FiscalDocument,

    /// <summary>The sale and return records that back those documents.</summary>
    TransactionRecord,

    /// <summary>Who looked the customer up, when and why - by fingerprint, never by CPF.</summary>
    AccessLog,
}

/// <summary>Why a category is kept, as LGPD art. 7 names it.</summary>
public enum LegalBasis
{
    ContractPerformance,
    LegitimateInterest,
    LegalObligation,
}

/// <summary>One category's regime: its basis, how long it stays, and whether an erasure request reaches it.</summary>
public sealed record RetentionRule(
    PersonalDataCategory Category,
    LegalBasis Basis,
    string Retention,
    bool ErasedOnRequest,
    LegalReference Reference);

/// <summary>
/// The table from ADR-0027, as code the erasure answer is built from - so the answer a
/// customer gets and the rule the system applies cannot drift apart. The operational
/// categories go on request; what a legal obligation keeps stays, with the obligation
/// named. Never one purge path for both.
/// </summary>
public static class RetentionPolicy
{
    private const string Lgpd = "urn:lex:br:federal:lei:2018-08-14;13709";
    private const string Ctn = "urn:lex:br:federal:lei:1966-10-25;5172";

    public static IReadOnlyList<RetentionRule> Rules { get; } =
    [
        new(PersonalDataCategory.CustomerReplica, LegalBasis.ContractPerformance, "while needed to identify the customer at a sale",
            ErasedOnRequest: true, LegalReference.From(Lgpd, "art. 18, VI")),
        new(PersonalDataCategory.StoreCache, LegalBasis.ContractPerformance, "until the sale closes, at most a day",
            ErasedOnRequest: true, LegalReference.From(Lgpd, "art. 18, VI")),
        new(PersonalDataCategory.FiscalDocument, LegalBasis.LegalObligation, "5 years from the tax event",
            ErasedOnRequest: false, LegalReference.From(Ctn, "art. 173")),
        new(PersonalDataCategory.TransactionRecord, LegalBasis.LegalObligation, "as long as the fiscal document it backs",
            ErasedOnRequest: false, LegalReference.From(Lgpd, "art. 16, I")),
        new(PersonalDataCategory.AccessLog, LegalBasis.LegitimateInterest, "accountability of who accessed the data",
            ErasedOnRequest: false, LegalReference.From(Lgpd, "art. 37")),
    ];

    public static RetentionRule Of(PersonalDataCategory category) => Rules.Single(r => r.Category == category);
}
