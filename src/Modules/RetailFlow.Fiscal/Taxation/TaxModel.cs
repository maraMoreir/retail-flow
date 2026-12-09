namespace RetailFlow.Fiscal.Taxation;

/// <summary>The company's tax regime: decides CST (regime normal) or CSOSN (Simples Nacional).</summary>
public enum TaxRegime
{
    SimplesNacional,
    Normal,
}

/// <summary>Regime normal only: lucro presumido is cumulative, lucro real non-cumulative.</summary>
public enum PisCofinsRegime
{
    Cumulative,
    NonCumulative,
}

/// <summary>How a product is treated for ICMS in this state - replicated from the ERP's tax matrix.</summary>
public enum IcmsTreatment
{
    /// <summary>CST 00.</summary>
    Taxed,

    /// <summary>CST 20: taxed on a reduced base.</summary>
    TaxedWithBaseReduction,

    /// <summary>CST 40.</summary>
    Exempt,

    /// <summary>CST 41.</summary>
    NotTaxed,

    /// <summary>CST 60: ICMS-ST already withheld upstream; nothing due at the till.</summary>
    StAlreadyWithheld,
}

public enum PisCofinsTreatment
{
    /// <summary>CST 01: taxed at the company's regime rate.</summary>
    Standard,

    /// <summary>CST 04: monophasic - taxed at the manufacturer, zero at retail (fuel, medicine, beverages...).</summary>
    Monophasic,

    /// <summary>CST 06: zero rate (cesta básica items, for instance).</summary>
    ZeroRate,
}

/// <summary>
/// A product's tax classification for one state, as the ERP's tax matrix defines it. The
/// POS does not decide any of it - it applies it, offline (ADR-0020).
/// </summary>
public sealed record TaxClassification(
    string Ncm,
    string? Cest,
    int Origin,
    string Cfop,
    IcmsTreatment Icms,
    decimal IcmsRate,
    decimal FcpRate = 0m,
    decimal IcmsBaseReduction = 0m,
    PisCofinsTreatment PisCofins = PisCofinsTreatment.Standard);

/// <summary>The issuing store's tax profile.</summary>
public sealed record StoreTaxProfile(string State, TaxRegime Regime, PisCofinsRegime PisCofinsRegime = PisCofinsRegime.NonCumulative);

/// <summary>
/// The IBS/CBS rates in force for a year - data, not code, because the transition
/// (EC 132/2023, LC 214/2025) changes them every year until 2033. 2026 is the test year:
/// CBS 0.9% and IBS 0.1%, informed on the document and offset against PIS/COFINS.
///
/// Whether the legacy taxes leave the IBS/CBS base is a flag for the same reason; it must
/// be confirmed by the tax team against the regulation in force, not assumed by code.
/// </summary>
public sealed record IbsCbsRates(int Year, decimal CbsRate, decimal IbsStateRate, decimal IbsMunicipalRate, bool ExcludeLegacyTaxesFromBase)
{
    public static readonly IbsCbsRates TestYear2026 = new(2026, CbsRate: 0.9m, IbsStateRate: 0.1m, IbsMunicipalRate: 0m, ExcludeLegacyTaxesFromBase: true);
}

/// <summary>
/// Approximate tax burden per NCM (federal, state and municipal percentages), as
/// published by the industry table the chain subscribes to. Lei 12.741/2012 asks for an
/// approximation on the consumer document, not for the exact figure.
/// </summary>
public sealed record ApproximateTaxRates(decimal Federal, decimal State, decimal Municipal)
{
    public decimal Total => Federal + State + Municipal;
}

/// <summary>One item to tax: its value after every discount, and its classification.</summary>
public sealed record TaxableItem(int Number, string Product, decimal Value, TaxClassification Classification, ApproximateTaxRates? Approximate = null);

/// <summary>A computed tax: code, base, rate, value - and the norms it rests on.</summary>
public sealed record TaxLine(string Tax, string Code, decimal Base, decimal Rate, decimal Value, IReadOnlyList<string> LegalBasis);

public sealed record ItemTaxes(int Number, string Product, string Cfop, IReadOnlyList<TaxLine> Taxes, decimal ApproximateTotal)
{
    public TaxLine Of(string tax) => Taxes.Single(t => t.Tax == tax);
}

public sealed record DocumentTaxes(IReadOnlyList<ItemTaxes> Items)
{
    public decimal Total(string tax) => Items.Sum(i => i.Taxes.Where(t => t.Tax == tax).Sum(t => t.Value));

    /// <summary>vTotTrib: the approximate burden the receipt must show (Lei 12.741).</summary>
    public decimal ApproximateTotal => Items.Sum(i => i.ApproximateTotal);
}
