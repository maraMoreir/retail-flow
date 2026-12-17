using System.Globalization;
using System.Xml.Linq;
using RetailFlow.Fiscal.Archive;
using RetailFlow.Fiscal.Danfe;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.Fiscal.Signing;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Fiscal.Host;

public sealed class FiscalAdminOptions
{
    public const string SectionName = "FiscalDeadlines";

    /// <summary>NFC-e cancellation window per state, in minutes (e.g. <c>"SP": 30</c>); states not listed use the default (ADR-0006).</summary>
    public Dictionary<string, int> NfceCancellationMinutes { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyDictionary<string, FiscalDeadlines> PerState() => NfceCancellationMinutes.ToDictionary(
        p => p.Key.ToUpperInvariant(),
        p => FiscalDeadlines.Default with { CancellationWindow = TimeSpan.FromMinutes(p.Value) },
        StringComparer.OrdinalIgnoreCase);
}

public enum AdminVerdict
{
    Done,
    NotFound,
    Refused,
    Rejected,
    Unavailable,
}

public sealed record AdminResult(AdminVerdict Verdict, string? Detail = null, string? Protocol = null)
{
    public static AdminResult Refused(string why) => new(AdminVerdict.Refused, why);

    public static AdminResult Unavailable(string why) => new(AdminVerdict.Unavailable, why);
}

/// <summary>A document with what its DANFE shows and whether it can still be cancelled - and if not, why.</summary>
public sealed record FiscalDocumentDetail(
    FiscalDocumentRow Document, DanfeView? Danfe, string? DanfeError, DateTimeOffset? CancellableUntil, string? CannotCancel);

public sealed record CancellationRequest(string Reason);

public sealed record InutilizationRequest(string Cnpj, string State, int Model, int Series, long First, long Last, string Reason);

/// <summary>
/// Fixing fiscal documents by hand, from the back office (ADR-0006): cancel an authorised
/// document inside the state's window, or inutilise numbers that were never used. Both are
/// signed in the cloud with the store's A1 from the vault (ADR-0019), sent to the state's
/// SEFAZ and archived with their protocol before the index changes.
///
/// Cancelling the fiscal document does not undo the sale: stock, cash and the ERP still see
/// it. That is a return (ADR-0017), and the screen says so.
/// </summary>
public sealed class FiscalAdministration(
    FiscalAdminStore store,
    IXmlArchive archive,
    ICertificateVault vault,
    ISefazClients sefaz,
    ReturnNfeOptions sefazOptions,
    FiscalAdminOptions deadlines,
    TimeProvider time,
    ILogger<FiscalAdministration> logger)
{
    private static readonly XNamespace Ns = NfceXmlBuilder.Ns;

    public const int MaxReason = 255;
    public const int MaxInutilizedNumbers = 1000;

    public async Task<FiscalDocumentDetail?> DetailAsync(TenantId tenant, Guid id, CancellationToken cancellationToken = default)
    {
        var row = await store.DocumentAsync(tenant, id, cancellationToken);
        if (row is null) return null;

        DanfeView? danfe = null;
        string? error = null;
        try
        {
            var xml = row.XmlUri is null ? null : await archive.ReadAsync(row.XmlUri, cancellationToken);
            if (xml is null) error = "O XML desta nota ainda não está no arquivo.";
            else danfe = DanfeView.Read(XDocument.Parse(xml));

            // The store archives the bare NFe; its protocol is in the index, not in the XML.
            if (danfe is { Protocol: null } && row.Protocol is not null) danfe = danfe with { Protocol = row.Protocol };
        }
        catch (Exception ex) when (ex is FormatException or System.Xml.XmlException)
        {
            error = "O XML arquivado não pôde ser lido: " + ex.Message;
        }

        var until = CancellableUntil(row, danfe);
        return new FiscalDocumentDetail(row, danfe, error, until, CannotCancel(row, until));
    }

    public async Task<AdminResult> CancelAsync(TenantId tenant, Guid id, string reason, string by, CancellationToken cancellationToken = default)
    {
        var detail = await DetailAsync(tenant, id, cancellationToken);
        if (detail is null) return new AdminResult(AdminVerdict.NotFound);
        var row = detail.Document;

        reason = (reason ?? string.Empty).Trim();
        if (reason.Length is < 15 or > MaxReason) return AdminResult.Refused($"A justificativa precisa ter de 15 a {MaxReason} caracteres.");
        if (detail.CannotCancel is { } why) return AdminResult.Refused(why);
        if (row.AccessKey is null || row.Protocol is null) return AdminResult.Refused("A nota não tem chave ou protocolo de autorização.");

        var key = AccessKey.Parse(row.AccessKey);
        var a1 = vault.For(key.Cnpj);
        if (a1 is null) return AdminResult.Unavailable($"O cofre não tem o certificado A1 do CNPJ {key.Cnpj}.");

        var issuedAt = detail.Danfe?.IssuedAt ?? row.CreatedAt;
        var now = time.GetUtcNow().ToOffset(issuedAt.Offset); // the store's local time, as the event is dated
        var signed = NfeSigner.Sign(FiscalEventsXml.Cancellation(key, row.Protocol, reason, now, sefazOptions.Environment), a1, "infEvento").Document;
        var answer = await sefaz.For(key.StateCode, a1, key.Model)
            .SendEventAsync(signed.ToString(SaveOptions.DisableFormatting), now.ToUnixTimeMilliseconds(), cancellationToken);

        if (!answer.Reached) return AdminResult.Unavailable("A SEFAZ não respondeu: " + answer.Reason + ". Nada mudou; tente de novo.");
        if (answer.StatusCode is not (SefazStatus.EventRegistered or SefazStatus.EventRegisteredNotLinked or CancelledOutOfTime))
        {
            return new AdminResult(AdminVerdict.Rejected, $"{answer.StatusCode} - {answer.Reason}");
        }

        var proc = Proc("procEventoNFe", "1.00", signed.Root!, answer.RawXml, "retEvento");
        var uri = await archive.StoreAtAsync(ArchivePath.ForEvent(tenant, key, issuedAt, FiscalEventsXml.CancellationEvent, 1), proc, cancellationToken);
        await store.MarkCancelledAsync(tenant, row, answer.Protocol ?? string.Empty, reason, uri, by, time.GetUtcNow(), cancellationToken);
        logger.LogWarning("Fiscal document {AccessKey} cancelled by {By}: protocol {Protocol}", key.Value, by, answer.Protocol);
        return new AdminResult(AdminVerdict.Done, answer.Reason, answer.Protocol);
    }

    public async Task<AdminResult> InutilizeAsync(TenantId tenant, InutilizationRequest request, string by, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var cnpj = new string((request.Cnpj ?? string.Empty).Where(char.IsAsciiDigit).ToArray());
        var reason = (request.Reason ?? string.Empty).Trim();
        int stateCode;
        try
        {
            stateCode = BrazilianStates.CodeOf(request.State ?? string.Empty);
        }
        catch (ArgumentOutOfRangeException)
        {
            return AdminResult.Refused("UF inválida.");
        }

        if (cnpj.Length != 14) return AdminResult.Refused("O CNPJ precisa ter 14 dígitos.");
        if (request.Model is not (55 or 65)) return AdminResult.Refused("O modelo é 65 (NFC-e) ou 55 (NF-e).");
        if (request.Series is < 0 or > 999) return AdminResult.Refused("A série vai de 0 a 999.");
        if (request.First < 1 || request.Last < request.First || request.Last > 999_999_999) return AdminResult.Refused("A faixa de números é inválida.");
        if (request.Last - request.First + 1 > MaxInutilizedNumbers) return AdminResult.Refused($"Inutilize no máximo {MaxInutilizedNumbers} números por vez.");
        if (reason.Length is < 15 or > MaxReason) return AdminResult.Refused($"A justificativa precisa ter de 15 a {MaxReason} caracteres.");

        var used = await store.NumbersInUseAsync(tenant, cnpj, request.Model, request.Series, request.First, request.Last, cancellationToken);
        if (used.Count > 0)
        {
            return AdminResult.Refused("Estes números já têm nota emitida e não podem ser inutilizados: "
                + string.Join(", ", used.Select(n => n.ToString(CultureInfo.InvariantCulture))) + ".");
        }

        var a1 = vault.For(cnpj);
        if (a1 is null) return AdminResult.Unavailable($"O cofre não tem o certificado A1 do CNPJ {cnpj}.");

        var now = time.GetUtcNow();
        var xml = FiscalEventsXml.Inutilization(stateCode, now.Year, cnpj, request.Model, request.Series, request.First, request.Last, reason, sefazOptions.Environment);
        var signed = NfeSigner.Sign(xml, a1, "infInut").Document;
        var answer = await sefaz.For(stateCode, a1, request.Model).InutilizeAsync(signed.ToString(SaveOptions.DisableFormatting), cancellationToken);

        if (!answer.Reached) return AdminResult.Unavailable("A SEFAZ não respondeu: " + answer.Reason + ". Nada mudou; tente de novo.");
        if (answer.StatusCode != SefazStatus.Inutilized) return new AdminResult(AdminVerdict.Rejected, $"{answer.StatusCode} - {answer.Reason}");

        var id = signed.Root!.Element(Ns + "infInut")!.Attribute("Id")!.Value;
        var uri = await archive.StoreAtAsync(
            ArchivePath.ForInutilization(tenant, cnpj, now, id), Proc("ProcInutNFe", "4.00", signed.Root!, answer.RawXml, "retInutNFe"), cancellationToken);
        await store.RecordInutilizationAsync(tenant, new InutilizationRow(
            Guid.CreateVersion7(), now, cnpj, stateCode, request.Model, request.Series, request.First, request.Last, reason,
            answer.Protocol ?? string.Empty, uri, by), cancellationToken);
        logger.LogWarning("Numbers {First}-{Last} of model {Model} series {Series} (CNPJ {Cnpj}) inutilised by {By}: protocol {Protocol}",
            request.First, request.Last, request.Model, request.Series, cnpj, by, answer.Protocol);
        return new AdminResult(AdminVerdict.Done, answer.Reason, answer.Protocol);
    }

    /// <summary>"Cancelamento homologado fora de prazo": accepted, but late.</summary>
    private const int CancelledOutOfTime = 155;

    private DateTimeOffset? CancellableUntil(FiscalDocumentRow row, DanfeView? danfe)
    {
        if (row.AccessKey is null) return null;
        var key = AccessKey.Parse(row.AccessKey);
        var from = danfe?.AuthorizedAt ?? danfe?.IssuedAt ?? row.CreatedAt;
        return from + FiscalWindows.Cancellation(row.Model, BrazilianStates.Abbreviation(key.StateCode), deadlines.PerState());
    }

    private string? CannotCancel(FiscalDocumentRow row, DateTimeOffset? until)
    {
        if (row.Status != "authorized")
        {
            return row.Status == "cancelled" ? "Esta nota já está cancelada." : $"Só uma nota autorizada pode ser cancelada (situação: {row.Status}).";
        }

        if (until is null) return "A nota não tem chave de acesso.";
        if (time.GetUtcNow() > until)
        {
            return string.Create(CultureInfo.GetCultureInfo("pt-BR"),
                $"O prazo de cancelamento terminou em {until.Value:dd/MM/yyyy HH:mm} (hora da loja). Fora do prazo, a correção é uma devolução (NF-e de entrada) - fale com a contabilidade.");
        }

        return null;
    }

    /// <summary>The signed request and SEFAZ's answer together, as the layout keeps them (procEventoNFe / ProcInutNFe).</summary>
    private static string Proc(string name, string version, XElement signed, string? rawAnswer, string answerElement)
    {
        var answer = rawAnswer is null ? null : XElement.Parse(rawAnswer).DescendantsAndSelf(Ns + answerElement).FirstOrDefault();
        return new XElement(Ns + name, new XAttribute("versao", version), signed, answer).ToString(SaveOptions.DisableFormatting);
    }
}
