using RetailFlow.SharedKernel.Legal;

namespace RetailFlow.Fiscal.Taxation;

/// <summary>
/// The norms the tax engine rests on, by LexML URN. Every computed tax carries the
/// references of the rules that produced it, so "why is this ICMS here?" has an answer
/// that points at a law, not at a line of code. The URNs key the ctresb-leis corpus and
/// resolve on normas.leg.br.
/// </summary>
public static class Legislation
{
    /// <summary>Lei Kandir: ICMS, base de cálculo "por dentro".</summary>
    public static readonly LegalReference Icms = LegalReference.From("urn:lex:br:federal:lei.complementar:1996-09-13;87");

    /// <summary>Simples Nacional: ICMS, PIS e COFINS recolhidos no DAS, não destacados na nota.</summary>
    public static readonly LegalReference SimplesNacional = LegalReference.From("urn:lex:br:federal:lei.complementar:2006-12-14;123");

    /// <summary>PIS não cumulativo.</summary>
    public static readonly LegalReference PisNonCumulative = LegalReference.From("urn:lex:br:federal:lei:2002-12-30;10637");

    /// <summary>COFINS não cumulativa.</summary>
    public static readonly LegalReference CofinsNonCumulative = LegalReference.From("urn:lex:br:federal:lei:2003-12-29;10833");

    /// <summary>PIS/COFINS cumulativos (lucro presumido).</summary>
    public static readonly LegalReference PisCofinsCumulative = LegalReference.From("urn:lex:br:federal:lei:1998-11-27;9718");

    /// <summary>Reforma tributária: IBS e CBS.</summary>
    public static readonly LegalReference ConstitutionalReform = LegalReference.From("urn:lex:br:federal:emenda.constitucional:2023-12-20;132");

    /// <summary>Lei complementar do IBS e da CBS, incluindo o ano de teste de 2026.</summary>
    public static readonly LegalReference IbsCbs = LegalReference.From("urn:lex:br:federal:lei.complementar:2025-01-16;214");

    /// <summary>Lei da transparência: valor aproximado dos tributos no documento ao consumidor.</summary>
    public static readonly LegalReference TaxTransparency = LegalReference.From("urn:lex:br:federal:lei:2012-12-08;12741");
}
