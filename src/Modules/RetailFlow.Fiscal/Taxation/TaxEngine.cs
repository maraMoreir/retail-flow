namespace RetailFlow.Fiscal.Taxation;

/// <summary>
/// Computes the tax composition of an NFC-e, item by item. Retail prices already include
/// the taxes (ICMS is calculated "por dentro"), so this never changes what the customer
/// pays - it produces what the document must declare: CST/CSOSN, bases, rates and values,
/// plus the IBS/CBS fields required from 2026 and the approximate burden of Lei 12.741.
///
/// A pure function of (item, store profile, year's rates): reproducible offline at the
/// store, and again in an audit. Values round half to even to cents, per tax, per item -
/// the document's totals are the sums of the items, which is what SEFAZ validates.
///
/// Scope, on purpose: consumer sales inside the state (NFC-e). Interstate operations,
/// DIFAL and ICMS-ST calculation (as opposed to ST already withheld) belong to NF-e and
/// stay out until a flow needs them.
/// </summary>
public static class TaxEngine
{
    public const string IcmsTax = "ICMS";
    public const string FcpTax = "FCP";
    public const string PisTax = "PIS";
    public const string CofinsTax = "COFINS";
    public const string CbsTax = "CBS";
    public const string IbsStateTax = "IBS-UF";
    public const string IbsMunicipalTax = "IBS-MUN";

    public static DocumentTaxes Compute(IReadOnlyList<TaxableItem> items, StoreTaxProfile store, IbsCbsRates? ibsCbs)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(store);
        return new DocumentTaxes([.. items.OrderBy(i => i.Number).Select(i => ComputeItem(i, store, ibsCbs))]);
    }

    public static ItemTaxes ComputeItem(TaxableItem item, StoreTaxProfile store, IbsCbsRates? ibsCbs)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(store);
        if (item.Value < 0m) throw new ArgumentOutOfRangeException(nameof(item), item.Value, "An item value cannot be negative.");

        var taxes = new List<TaxLine>();
        var c = item.Classification;

        var (icms, fcp) = store.Regime == TaxRegime.SimplesNacional ? SimplesIcms(item) : NormalIcms(item);
        taxes.Add(icms);
        if (fcp is not null) taxes.Add(fcp);

        var (pis, cofins) = PisCofins(item.Value, c.PisCofins, store);
        taxes.Add(pis);
        taxes.Add(cofins);

        if (ibsCbs is not null)
        {
            var legacy = ibsCbs.ExcludeLegacyTaxesFromBase ? icms.Value + (fcp?.Value ?? 0m) + pis.Value + cofins.Value : 0m;
            var basis = Cents(item.Value - legacy);
            string[] refs = [Legislation.ConstitutionalReform.ToString(), Legislation.IbsCbs.ToString()];
            taxes.Add(new TaxLine(CbsTax, "000", basis, ibsCbs.CbsRate, Cents(basis * ibsCbs.CbsRate / 100m), refs));
            taxes.Add(new TaxLine(IbsStateTax, "000", basis, ibsCbs.IbsStateRate, Cents(basis * ibsCbs.IbsStateRate / 100m), refs));
            taxes.Add(new TaxLine(IbsMunicipalTax, "000", basis, ibsCbs.IbsMunicipalRate, Cents(basis * ibsCbs.IbsMunicipalRate / 100m), refs));
        }

        var approximate = item.Approximate is null ? 0m : Cents(item.Value * item.Approximate.Total / 100m);
        return new ItemTaxes(item.Number, item.Product, c.Cfop, taxes, approximate);
    }

    private static (TaxLine Icms, TaxLine? Fcp) NormalIcms(TaxableItem item)
    {
        var c = item.Classification;
        string[] refs = [Legislation.Icms.ToString()];
        switch (c.Icms)
        {
            case IcmsTreatment.Taxed:
            case IcmsTreatment.TaxedWithBaseReduction:
                var reduced = c.Icms == IcmsTreatment.TaxedWithBaseReduction;
                var basis = Cents(item.Value * (1m - (reduced ? c.IcmsBaseReduction / 100m : 0m)));
                var icms = new TaxLine(IcmsTax, reduced ? "20" : "00", basis, c.IcmsRate, Cents(basis * c.IcmsRate / 100m), refs);
                var fcp = c.FcpRate > 0m ? new TaxLine(FcpTax, icms.Code, basis, c.FcpRate, Cents(basis * c.FcpRate / 100m), refs) : null;
                return (icms, fcp);

            case IcmsTreatment.Exempt:
                return (new TaxLine(IcmsTax, "40", 0m, 0m, 0m, refs), null);

            case IcmsTreatment.NotTaxed:
                return (new TaxLine(IcmsTax, "41", 0m, 0m, 0m, refs), null);

            case IcmsTreatment.StAlreadyWithheld:
                // Withheld upstream by the substitute; the retail sale declares it, owes nothing.
                return (new TaxLine(IcmsTax, "60", 0m, 0m, 0m, refs), null);

            default:
                throw new ArgumentOutOfRangeException(nameof(item), c.Icms, "Unknown ICMS treatment.");
        }
    }

    /// <summary>Simples Nacional: CSOSN, nothing highlighted - the tax is in the DAS.</summary>
    private static (TaxLine Icms, TaxLine? Fcp) SimplesIcms(TaxableItem item)
    {
        string[] refs = [Legislation.SimplesNacional.ToString(), Legislation.Icms.ToString()];
        var csosn = item.Classification.Icms switch
        {
            IcmsTreatment.Taxed or IcmsTreatment.TaxedWithBaseReduction => "102",
            IcmsTreatment.StAlreadyWithheld => "500",
            IcmsTreatment.Exempt or IcmsTreatment.NotTaxed => "400",
            _ => throw new ArgumentOutOfRangeException(nameof(item), item.Classification.Icms, "Unknown ICMS treatment."),
        };
        return (new TaxLine(IcmsTax, csosn, 0m, 0m, 0m, refs), null);
    }

    private static (TaxLine Pis, TaxLine Cofins) PisCofins(decimal value, PisCofinsTreatment treatment, StoreTaxProfile store)
    {
        if (store.Regime == TaxRegime.SimplesNacional)
        {
            // CST 49: other outgoing operations; paid inside the DAS, nothing on the document.
            string[] simples = [Legislation.SimplesNacional.ToString()];
            return (new TaxLine(PisTax, "49", 0m, 0m, 0m, simples), new TaxLine(CofinsTax, "49", 0m, 0m, 0m, simples));
        }

        var cumulative = store.PisCofinsRegime == PisCofinsRegime.Cumulative;
        string[] pisRefs = [cumulative ? Legislation.PisCofinsCumulative.ToString() : Legislation.PisNonCumulative.ToString()];
        string[] cofinsRefs = [cumulative ? Legislation.PisCofinsCumulative.ToString() : Legislation.CofinsNonCumulative.ToString()];

        switch (treatment)
        {
            case PisCofinsTreatment.Monophasic:
                return (new TaxLine(PisTax, "04", 0m, 0m, 0m, pisRefs), new TaxLine(CofinsTax, "04", 0m, 0m, 0m, cofinsRefs));

            case PisCofinsTreatment.ZeroRate:
                return (new TaxLine(PisTax, "06", 0m, 0m, 0m, pisRefs), new TaxLine(CofinsTax, "06", 0m, 0m, 0m, cofinsRefs));

            default:
                var (pisRate, cofinsRate) = cumulative ? (0.65m, 3.00m) : (1.65m, 7.60m);
                var basis = Cents(value);
                return (
                    new TaxLine(PisTax, "01", basis, pisRate, Cents(basis * pisRate / 100m), pisRefs),
                    new TaxLine(CofinsTax, "01", basis, cofinsRate, Cents(basis * cofinsRate / 100m), cofinsRefs));
        }
    }

    private static decimal Cents(decimal value) => decimal.Round(value, 2, MidpointRounding.ToEven);
}
