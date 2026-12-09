namespace RetailFlow.Api.Stores;

/// <summary>A store as the Admin sends it.</summary>
public sealed record StoreRequest(
    string? Code, string? Name, string? Document, string? StateCode, string? TimeZone, string? DayStart, bool Active = true, bool Pilot = false);

/// <summary>A store checked and normalised, ready to be written.</summary>
public sealed record StoreRecord(
    Guid Id, string Code, string Name, string Document, string StateCode, string TimeZone, TimeOnly DayStart, bool Active, bool Pilot);

/// <summary>
/// What makes a store's registration valid. The CNPJ names the branch's A1 certificate
/// (ADR-0019) and the UF its fiscal deadlines (ADR-0006); the time zone and the start of the
/// business day decide which day a sale after midnight belongs to (BusinessDate.Resolve,
/// ADR-0031), so a wrong one moves money between days.
/// </summary>
public static class StoreRules
{
    public static readonly IReadOnlySet<string> States = new HashSet<string>(StringComparer.Ordinal)
    {
        "AC", "AL", "AP", "AM", "BA", "CE", "DF", "ES", "GO", "MA", "MT", "MS", "MG", "PA", "PB", "PR",
        "PE", "PI", "RJ", "RN", "RS", "RO", "RR", "SC", "SP", "SE", "TO",
    };

    /// <summary>The business day may start from midnight up to noon; later would put a whole morning in "yesterday".</summary>
    public static readonly TimeOnly LatestDayStart = new(12, 0);

    public static (StoreRecord? Store, string? Problem) Check(Guid id, StoreRequest? body)
    {
        if (id == Guid.Empty || body is null) return (null, "stores.malformed");

        var code = body.Code?.Trim() ?? string.Empty;
        var name = body.Name?.Trim() ?? string.Empty;
        if (code.Length is 0 or > 20) return (null, "stores.invalid_code");
        if (name.Length is 0 or > 120) return (null, "stores.invalid_name");

        var document = new string((body.Document ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        if (!IsCnpj(document)) return (null, "stores.invalid_cnpj");

        var state = body.StateCode?.Trim().ToUpperInvariant() ?? string.Empty;
        if (!States.Contains(state)) return (null, "stores.invalid_state");

        var zone = body.TimeZone?.Trim() ?? string.Empty;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _)) return (null, "stores.invalid_time_zone");

        if (!TimeOnly.TryParseExact(body.DayStart?.Trim(), "HH:mm", out var dayStart) || dayStart >= LatestDayStart)
        {
            return (null, "stores.invalid_day_start");
        }

        return (new StoreRecord(id, code, name, document, state, zone, dayStart, body.Active, body.Pilot), null);
    }

    /// <summary>The two check digits of a CNPJ (14 digits, not all equal).</summary>
    public static bool IsCnpj(string digits)
    {
        if (digits.Length != 14 || digits.All(c => c == digits[0])) return false;

        static int Digit(string d, int length)
        {
            int[] weights = length == 12 ? [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2] : [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
            var sum = 0;
            for (var i = 0; i < length; i++) sum += (d[i] - '0') * weights[i];
            var rest = sum % 11;
            return rest < 2 ? 0 : 11 - rest;
        }

        return Digit(digits, 12) == digits[12] - '0' && Digit(digits, 13) == digits[13] - '0';
    }
}
