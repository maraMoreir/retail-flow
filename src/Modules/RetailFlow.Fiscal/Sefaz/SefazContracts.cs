using RetailFlow.Fiscal.Nfce;

namespace RetailFlow.Fiscal.Sefaz;

/// <summary>
/// What a SEFAZ call concluded. <see cref="Reached"/> false means the request may or may
/// not have arrived - a timeout is not a "no" (ADR-0006), which is why the caller must
/// consult the key before re-issuing.
/// </summary>
public sealed record SefazAnswer(bool Reached, int StatusCode, string Reason, string? Protocol = null, DateTimeOffset? ReceivedAt = null, string? RawXml = null)
{
    public static SefazAnswer Unreachable(string why) => new(false, 0, why);

    public bool Authorized => Reached && StatusCode is SefazStatus.Authorized or SefazStatus.AuthorizedOutOfTime;
}

/// <summary>The cStat values the flows branch on. Everything else is a rejection with its reason.</summary>
public static class SefazStatus
{
    public const int Authorized = 100;
    public const int Cancelled = 101;
    public const int Inutilized = 102;
    public const int BatchProcessed = 104;
    public const int ServiceRunning = 107;
    public const int ServiceStoppedMomentarily = 108;
    public const int ServiceStoppedNoForecast = 109;
    public const int AuthorizedOutOfTime = 150;
    public const int EventRegistered = 135;
    public const int EventRegisteredNotLinked = 136;
    public const int Duplicate = 204;
    public const int NotFound = 217;
    public const int DuplicateWithDifferentKey = 539;

    /// <summary>The service itself says it is down: contingency, not a business rejection.</summary>
    public static bool IsUnavailable(int code) => code is ServiceStoppedMomentarily or ServiceStoppedNoForecast;

    public static bool IsDuplicate(int code) => code is Duplicate or DuplicateWithDifferentKey;
}

/// <summary>The SEFAZ web services, per state and environment (ADR-0006: one circuit per state, never global).</summary>
public interface ISefazClient
{
    Task<SefazAnswer> AuthorizeAsync(string signedNfeXml, long batchId, CancellationToken cancellationToken = default);

    Task<SefazAnswer> ConsultAsync(AccessKey key, CancellationToken cancellationToken = default);

    Task<SefazAnswer> StatusAsync(CancellationToken cancellationToken = default);

    Task<SefazAnswer> SendEventAsync(string signedEventXml, long batchId, CancellationToken cancellationToken = default);

    Task<SefazAnswer> InutilizeAsync(string signedInutilizationXml, CancellationToken cancellationToken = default);
}

public sealed record SefazEndpoints(Uri Authorization, Uri Consultation, Uri Status, Uri Events, Uri Inutilization)
{
    /// <summary>
    /// São Paulo, NFC-e, homologação. Per-state URLs belong in configuration; this set is
    /// the default for the first state, to be confirmed against the portal before use.
    /// </summary>
    public static readonly SefazEndpoints SaoPauloNfceHomologation = new(
        new Uri("https://homologacao.nfce.fazenda.sp.gov.br/ws/NFeAutorizacao4.asmx"),
        new Uri("https://homologacao.nfce.fazenda.sp.gov.br/ws/NFeConsultaProtocolo4.asmx"),
        new Uri("https://homologacao.nfce.fazenda.sp.gov.br/ws/NFeStatusServico4.asmx"),
        new Uri("https://homologacao.nfce.fazenda.sp.gov.br/ws/NFeRecepcaoEvento4.asmx"),
        new Uri("https://homologacao.nfce.fazenda.sp.gov.br/ws/NFeInutilizacao4.asmx"));

    /// <summary>São Paulo, NF-e (model 55), homologação - the return NF-e the cloud issues. Same caveat: confirm against the portal.</summary>
    public static readonly SefazEndpoints SaoPauloNfeHomologation = new(
        new Uri("https://homologacao.nfe.fazenda.sp.gov.br/ws/nfeautorizacao4.asmx"),
        new Uri("https://homologacao.nfe.fazenda.sp.gov.br/ws/nfeconsultaprotocolo4.asmx"),
        new Uri("https://homologacao.nfe.fazenda.sp.gov.br/ws/nfestatusservico4.asmx"),
        new Uri("https://homologacao.nfe.fazenda.sp.gov.br/ws/nferecepcaoevento4.asmx"),
        new Uri("https://homologacao.nfe.fazenda.sp.gov.br/ws/nfeinutilizacao4.asmx"));
}
