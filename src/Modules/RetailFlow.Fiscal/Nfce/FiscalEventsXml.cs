using System.Globalization;
using System.Xml.Linq;

namespace RetailFlow.Fiscal.Nfce;

/// <summary>The unsigned XML of the fiscal acts that are not a document: cancellation and inutilização.</summary>
public static class FiscalEventsXml
{
    private static readonly XNamespace Ns = NfceXmlBuilder.Ns;

    public const string CancellationEvent = "110111";

    /// <summary>
    /// Cancellation event (110111), for a document authorized moments ago - inside the
    /// state's window (<see cref="FiscalDeadlines"/>). After that window, undoing a sale is
    /// a return with its own document (ADR-0017), not this.
    /// </summary>
    public static XDocument Cancellation(AccessKey key, string protocol, string reason, DateTimeOffset at, int environment, int sequence = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protocol);
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 15)
        {
            throw new ArgumentException("A cancellation reason needs at least 15 characters.", nameof(reason));
        }

        var id = string.Create(CultureInfo.InvariantCulture, $"ID{CancellationEvent}{key.Value}{sequence:00}");
        return new XDocument(new XElement(Ns + "evento", new XAttribute("versao", "1.00"),
            new XElement(Ns + "infEvento", new XAttribute("Id", id),
                new XElement(Ns + "cOrgao", key.StateCode),
                new XElement(Ns + "tpAmb", environment),
                new XElement(Ns + "CNPJ", key.Cnpj),
                new XElement(Ns + "chNFe", key.Value),
                new XElement(Ns + "dhEvento", at.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture)),
                new XElement(Ns + "tpEvento", CancellationEvent),
                new XElement(Ns + "nSeqEvento", sequence),
                new XElement(Ns + "verEvento", "1.00"),
                new XElement(Ns + "detEvento", new XAttribute("versao", "1.00"),
                    new XElement(Ns + "descEvento", "Cancelamento"),
                    new XElement(Ns + "nProt", protocol),
                    new XElement(Ns + "xJust", reason.Trim())))));
    }

    /// <summary>
    /// Inutilização: formally burns numbers that were leased and never used, so the
    /// numbering has no unexplained gap at an audit (ADR-0006).
    /// </summary>
    public static XDocument Inutilization(int stateCode, int year, string cnpj, int model, int series, long first, long last, string reason, int environment)
    {
        if (first < 1 || last < first) throw new ArgumentOutOfRangeException(nameof(last), $"Invalid range {first}..{last}.");
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 15)
        {
            throw new ArgumentException("An inutilização reason needs at least 15 characters.", nameof(reason));
        }

        var yy = (year % 100).ToString("00", CultureInfo.InvariantCulture);
        var id = string.Create(CultureInfo.InvariantCulture, $"ID{stateCode:00}{yy}{cnpj}{model:00}{series:000}{first:000000000}{last:000000000}");
        return new XDocument(new XElement(Ns + "inutNFe", new XAttribute("versao", "4.00"),
            new XElement(Ns + "infInut", new XAttribute("Id", id),
                new XElement(Ns + "tpAmb", environment),
                new XElement(Ns + "xServ", "INUTILIZAR"),
                new XElement(Ns + "cUF", stateCode.ToString("00", CultureInfo.InvariantCulture)),
                new XElement(Ns + "ano", yy),
                new XElement(Ns + "CNPJ", cnpj),
                new XElement(Ns + "mod", model),
                new XElement(Ns + "serie", series),
                new XElement(Ns + "nNFIni", first),
                new XElement(Ns + "nNFFin", last),
                new XElement(Ns + "xJust", reason.Trim()))));
    }
}

/// <summary>
/// Deadlines that vary by state and change over time - configuration, never constants
/// in code (ADR-0006). The defaults are the common case and must be confirmed per state.
/// </summary>
public sealed record FiscalDeadlines(TimeSpan CancellationWindow, TimeSpan ContingencyTransmission)
{
    public static readonly FiscalDeadlines Default = new(TimeSpan.FromMinutes(30), TimeSpan.FromHours(24));

    public static FiscalDeadlines For(string state, IReadOnlyDictionary<string, FiscalDeadlines>? perState) =>
        perState is not null && perState.TryGetValue(state, out var d) ? d : Default;
}
