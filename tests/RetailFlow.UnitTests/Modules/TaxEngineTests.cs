using RetailFlow.Fiscal.Taxation;

namespace RetailFlow.UnitTests.Modules;

public class TaxEngineTests
{
    private static readonly StoreTaxProfile LucroReal = new("SP", TaxRegime.Normal, PisCofinsRegime.NonCumulative);
    private static readonly StoreTaxProfile LucroPresumido = new("SP", TaxRegime.Normal, PisCofinsRegime.Cumulative);
    private static readonly StoreTaxProfile Simples = new("SP", TaxRegime.SimplesNacional);

    private static TaxClassification Taxed18(decimal fcp = 0m) => new("09012100", null, 0, "5102", IcmsTreatment.Taxed, 18m, fcp);

    private static ItemTaxes Tax(TaxableItem item, StoreTaxProfile store, IbsCbsRates? rates = null) =>
        TaxEngine.ComputeItem(item, store, rates);

    [Fact]
    public void ATaxedItem_HasIcmsOnItsValue_PorDentro()
    {
        var taxes = Tax(new TaxableItem(1, "cafe", 19.90m, Taxed18()), LucroReal);

        var icms = taxes.Of(TaxEngine.IcmsTax);
        Assert.Equal(("00", 19.90m, 18m, 3.58m), (icms.Code, icms.Base, icms.Rate, icms.Value)); // 3.582 -> 3.58
        Assert.Contains("1996-09-13;87", Assert.Single(icms.LegalBasis), StringComparison.Ordinal);
    }

    [Fact]
    public void AReducedBase_IsTaxedOnTheReducedValue()
    {
        var c = new TaxClassification("02013000", null, 0, "5102", IcmsTreatment.TaxedWithBaseReduction, 18m, IcmsBaseReduction: 61.11m);

        var icms = Tax(new TaxableItem(1, "carne", 100m, c), LucroReal).Of(TaxEngine.IcmsTax);

        Assert.Equal(("20", 38.89m, 7.00m), (icms.Code, icms.Base, icms.Value)); // 18% of 38.89 = 7.0002
    }

    [Fact]
    public void Fcp_IsAddedOnTheSameBase()
    {
        var taxes = Tax(new TaxableItem(1, "bebida", 10m, Taxed18(fcp: 2m)), LucroReal);

        Assert.Equal(0.20m, taxes.Of(TaxEngine.FcpTax).Value);
    }

    [Fact]
    public void StAlreadyWithheld_IsDeclared_NotCharged()
    {
        var c = new TaxClassification("22030000", "0302100", 0, "5405", IcmsTreatment.StAlreadyWithheld, 0m);

        var icms = Tax(new TaxableItem(1, "cerveja", 6.99m, c), LucroReal).Of(TaxEngine.IcmsTax);

        Assert.Equal(("60", 0m), (icms.Code, icms.Value));
    }

    [Fact]
    public void TheSimplesNacional_UsesCsosn_AndHighlightsNothing()
    {
        var taxes = Tax(new TaxableItem(1, "cafe", 19.90m, Taxed18()), Simples);

        Assert.Equal(("102", 0m), (taxes.Of(TaxEngine.IcmsTax).Code, taxes.Of(TaxEngine.IcmsTax).Value));
        Assert.Equal(("49", 0m), (taxes.Of(TaxEngine.PisTax).Code, taxes.Of(TaxEngine.PisTax).Value));
    }

    [Theory]
    [InlineData(PisCofinsRegime.NonCumulative, 1.65, 7.60)]
    [InlineData(PisCofinsRegime.Cumulative, 0.65, 3.00)]
    public void PisCofins_FollowTheCompanysRegime(PisCofinsRegime regime, decimal pisRate, decimal cofinsRate)
    {
        var taxes = Tax(new TaxableItem(1, "cafe", 100m, Taxed18()), new StoreTaxProfile("SP", TaxRegime.Normal, regime));

        Assert.Equal(pisRate, taxes.Of(TaxEngine.PisTax).Value);
        Assert.Equal(cofinsRate, taxes.Of(TaxEngine.CofinsTax).Value);
    }

    [Fact]
    public void AMonophasicProduct_PaysNoPisCofinsAtRetail()
    {
        var c = Taxed18() with { PisCofins = PisCofinsTreatment.Monophasic };

        var taxes = Tax(new TaxableItem(1, "remedio", 50m, c), LucroPresumido);

        Assert.Equal(("04", 0m), (taxes.Of(TaxEngine.CofinsTax).Code, taxes.Of(TaxEngine.CofinsTax).Value));
    }

    [Fact]
    public void IbsCbs2026_AreInformed_OnTheBaseWithoutTheLegacyTaxes()
    {
        // 100.00 - ICMS 18.00 - PIS 1.65 - COFINS 7.60 = 72.75; CBS 0.9% = 0.65, IBS 0.1% = 0.07.
        var taxes = Tax(new TaxableItem(1, "cafe", 100m, Taxed18()), LucroReal, IbsCbsRates.TestYear2026);

        var cbs = taxes.Of(TaxEngine.CbsTax);
        Assert.Equal((72.75m, 0.65m), (cbs.Base, cbs.Value));
        Assert.Equal(0.07m, taxes.Of(TaxEngine.IbsStateTax).Value);
        Assert.Contains(cbs.LegalBasis, r => r.Contains("2025-01-16;214", StringComparison.Ordinal));
    }

    [Fact]
    public void WithoutIbsCbsRates_NoIbsCbsLines()
    {
        var taxes = Tax(new TaxableItem(1, "cafe", 100m, Taxed18()), LucroReal);

        Assert.DoesNotContain(taxes.Taxes, t => t.Tax == TaxEngine.CbsTax);
    }

    [Fact]
    public void TheApproximateBurden_IsShownPerLei12741()
    {
        var item = new TaxableItem(1, "cafe", 19.90m, Taxed18(), new ApproximateTaxRates(Federal: 13.45m, State: 18m, Municipal: 0m));

        var document = TaxEngine.Compute([item, item with { Number = 2 }], LucroReal, null);

        Assert.Equal(12.52m, document.ApproximateTotal); // 31.45% of 19.90 = 6.25855 -> 6.26 per item
    }

    [Fact]
    public void DocumentTotals_AreTheSumOfTheRoundedItems()
    {
        // SEFAZ checks the total against the items; rounding the total separately drifts.
        TaxableItem[] items = [.. Enumerable.Range(1, 3).Select(n => new TaxableItem(n, "x", 0.25m, Taxed18()))];

        var document = TaxEngine.Compute(items, LucroReal, null);

        Assert.Equal(0.12m, document.Total(TaxEngine.IcmsTax)); // 3 x round(0.045) = 3 x 0.04
    }
}
