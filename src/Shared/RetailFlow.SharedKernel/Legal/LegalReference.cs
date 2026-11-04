namespace RetailFlow.SharedKernel.Legal;

/// <summary>
/// The legal basis a rule rests on, identified by its LexML URN
/// (e.g. <c>urn:lex:br:federal:lei.complementar:1996-09-13;87</c>).
///
/// The URN is the standard identifier of Brazilian legislation - normas.leg.br resolves
/// it, and the ctresb-leis corpus keys every file by it. Depending on the URN rather than
/// on any one copy of the text means a tax or retention rule stays traceable even when a
/// particular source is incomplete, which is the case today for several norms this
/// system needs.
/// </summary>
public readonly record struct LegalReference
{
    private const string Prefix = "urn:lex:br:";

    public string Urn { get; }

    /// <summary>Article, paragraph or item, when the rule rests on a specific provision.</summary>
    public string? Provision { get; }

    private LegalReference(string urn, string? provision)
    {
        Urn = urn;
        Provision = provision;
    }

    public static LegalReference From(string urn, string? provision = null)
    {
        if (string.IsNullOrWhiteSpace(urn) || !urn.Trim().StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"A legal reference must be a LexML URN starting with '{Prefix}'.", nameof(urn));
        }

        return new LegalReference(urn.Trim(), string.IsNullOrWhiteSpace(provision) ? null : provision.Trim());
    }

    public Uri ResolverUri => new("https://normas.leg.br/?urn=" + Urn);

    public override string ToString() => Provision is null ? Urn : $"{Urn} {Provision}";
}
