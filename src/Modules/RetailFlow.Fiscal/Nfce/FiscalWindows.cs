namespace RetailFlow.Fiscal.Nfce;

/// <summary>
/// The time limits a back-office person meets when fixing a document by hand (ADR-0006):
/// cancellation counts from the authorisation, inutilização from the month the number was
/// skipped. The NFC-e window varies by state and comes from <see cref="FiscalDeadlines"/>;
/// the NF-e has the national 24 hours.
/// </summary>
public static class FiscalWindows
{
    public static readonly TimeSpan NfeCancellation = TimeSpan.FromHours(24);

    public static TimeSpan Cancellation(int model, string state, IReadOnlyDictionary<string, FiscalDeadlines>? perState) =>
        model == 55 ? NfeCancellation : FiscalDeadlines.For(state, perState).CancellationWindow;

    /// <summary>Inutilização of a number skipped in <paramref name="month"/>: by the 10th of the following month.</summary>
    public static DateOnly InutilizationDue(int year, int month) => new DateOnly(year, month, 1).AddMonths(1).AddDays(9);
}

/// <summary>IBGE state code (cUF, the first two digits of the access key) to its abbreviation.</summary>
public static class BrazilianStates
{
    private static readonly Dictionary<int, string> ByCode = new()
    {
        [11] = "RO", [12] = "AC", [13] = "AM", [14] = "RR", [15] = "PA", [16] = "AP", [17] = "TO",
        [21] = "MA", [22] = "PI", [23] = "CE", [24] = "RN", [25] = "PB", [26] = "PE", [27] = "AL", [28] = "SE", [29] = "BA",
        [31] = "MG", [32] = "ES", [33] = "RJ", [35] = "SP",
        [41] = "PR", [42] = "SC", [43] = "RS",
        [50] = "MS", [51] = "MT", [52] = "GO", [53] = "DF",
    };

    public static string Abbreviation(int code) =>
        ByCode.TryGetValue(code, out var uf) ? uf : throw new ArgumentOutOfRangeException(nameof(code), code, "Not an IBGE state code.");

    public static int CodeOf(string abbreviation) =>
        ByCode.FirstOrDefault(p => string.Equals(p.Value, abbreviation, StringComparison.OrdinalIgnoreCase)) is { Value: not null } p
            ? p.Key
            : throw new ArgumentOutOfRangeException(nameof(abbreviation), abbreviation, "Not a Brazilian state.");
}
