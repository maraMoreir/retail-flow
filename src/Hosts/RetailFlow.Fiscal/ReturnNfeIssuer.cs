using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using JasperFx.Core;
using RetailFlow.Contracts.Returns;
using RetailFlow.Fiscal.Archive;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Nfe;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.Fiscal.Signing;
using RetailFlow.SharedKernel.Identity;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;

namespace RetailFlow.Fiscal.Host;

public sealed class ReturnNfeOptions
{
    public const string SectionName = "ReturnNfe";

    /// <summary>The NF-e series the cloud numbers returns in - its own cursor, apart from the stores' NFC-e series.</summary>
    public int Series { get; init; } = 1;

    public int Environment { get; init; } = NfceDocument.Homologation;

    /// <summary>Nobody is waiting at a till for this one: a generous timeout, unlike the store's 5 s.</summary>
    public int SefazTimeoutSeconds { get; init; } = 30;
}

/// <summary>
/// The store's A1, for documents the cloud signs on its behalf (ADR-0006: NF-e is issued in
/// the cloud). The central vault holds it to provision the stores (ADR-0019); the cloud
/// reads it from there. Null when the vault has none for the CNPJ yet.
/// </summary>
public interface ICertificateVault
{
    X509Certificate2? For(string cnpj);
}

/// <summary>
/// The vault as configuration: <c>Certificates:{cnpj}:Pfx</c> (base64) and
/// <c>Certificates:{cnpj}:Password</c>, supplied by the secret store or the environment -
/// never by a file in the repository. Loaded once per CNPJ and kept for the process.
/// </summary>
public sealed class ConfiguredCertificateVault(IConfiguration configuration) : ICertificateVault, IDisposable
{
    private readonly ConcurrentDictionary<string, X509Certificate2?> _loaded = new(StringComparer.Ordinal);

    public X509Certificate2? For(string cnpj) => _loaded.GetOrAdd(cnpj, c =>
        configuration[$"Certificates:{c}:Pfx"] is { Length: > 0 } pfx
            ? X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(pfx), configuration[$"Certificates:{c}:Password"], X509KeyStorageFlags.EphemeralKeySet)
            : null);

    public void Dispose()
    {
        foreach (var certificate in _loaded.Values) certificate?.Dispose();
    }
}

/// <summary>SEFAZ per state (ADR-0006: one circuit per state, never global), with mutual TLS under the issuer's A1.</summary>
public interface ISefazClients
{
    /// <summary>The web services of <paramref name="stateCode"/> for <paramref name="model"/>: NFC-e (65) and NF-e (55) have their own.</summary>
    ISefazClient For(int stateCode, X509Certificate2 a1, int model);
}

public sealed class SoapSefazClients(ReturnNfeOptions options) : ISefazClients, IDisposable
{
    private static readonly Dictionary<(int State, int Model), SefazEndpoints> Endpoints = new()
    {
        [(35, 55)] = SefazEndpoints.SaoPauloNfeHomologation,
        [(35, 65)] = SefazEndpoints.SaoPauloNfceHomologation,
    };

    private readonly ConcurrentDictionary<string, HttpClient> _clients = new(StringComparer.Ordinal);

    public ISefazClient For(int stateCode, X509Certificate2 a1, int model)
    {
        ArgumentNullException.ThrowIfNull(a1);
        var endpoints = Endpoints.GetValueOrDefault((stateCode, model))
            ?? throw new InvalidOperationException($"No model {model} endpoints configured for state {stateCode}.");
        var http = _clients.GetOrAdd($"{stateCode}:{a1.Thumbprint}", _ =>
        {
            var handler = new SocketsHttpHandler();
            handler.SslOptions.ClientCertificates = [a1];
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(options.SefazTimeoutSeconds) };
        });
        return new SefazSoapClient(http, endpoints, stateCode, options.Environment);
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values) client.Dispose();
    }
}

/// <summary>Something the NF-e needs is not there yet - the store's NFC-e, the A1, SEFAZ. Retried later, never dropped.</summary>
public sealed class ReturnNfeNotReadyException(string message) : Exception(message);

public enum ReturnNfeOutcome
{
    Authorized,
    Rejected,
    NoConsumer,

    /// <summary>The sale's NFC-e was cancelled: no return NF-e is due.</summary>
    OriginalCancelled,
}

/// <summary>
/// Issues the return NF-e of a completed return (ADR-0017, ADR-0006): model 55, issued in
/// the cloud under the store's CNPJ, built from the store's authorised NFC-e.
/// <list type="number">
/// <item>Already authorised or rejected → nothing; the event is redelivered, the document is not reissued.</item>
/// <item>The store's NFC-e is not in the archive yet, or the vault has no A1 → not ready, retried later.
/// Checked before a number is taken, so waiting burns no number.</item>
/// <item>Numbered from the cloud's own cursor, signed, and recorded <i>before</i> SEFAZ is called.</item>
/// <item>No answer → indeterminate; the next attempt consults the key before sending again (ADR-0006:
/// a timeout is not a "no", and sending blind risks cStat 204/539).</item>
/// <item>Authorised → archived (NF-e + protocol) and the in-flight XML leaves the index.
/// Rejected → recorded with SEFAZ's reason, for a person to act on: a retry would be rejected the same way.</item>
/// </list>
/// The NFC-e items are the sale's lines in order, so a sale line is the original's nItem.
/// </summary>
public sealed partial class ReturnNfeIssuer(
    FiscalDocumentStore documents,
    IXmlArchive archive,
    NumberRangeAllocator numbers,
    ICertificateVault vault,
    ISefazClients sefaz,
    ReturnNfeOptions options,
    TimeProvider time,
    ILogger<ReturnNfeIssuer> logger)
{
    /// <summary>The cloud issuer, as the holder of the number leases it takes for itself.</summary>
    public static readonly DeviceId CloudIssuer = DeviceId.From(Guid.Parse("0196a1d4-0000-7000-8000-00000000f15c"));

    private static readonly Dictionary<string, string> ReasonText = new(StringComparer.Ordinal)
    {
        ["defect"] = "defeito", ["regret"] = "arrependimento", ["divergence"] = "divergencia", ["warranty"] = "garantia",
    };

    public async Task<ReturnNfeOutcome> IssueAsync(ReturnCompletedV1 completed, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completed);
        var tenant = TenantId.From(completed.TenantId);

        var document = await documents.ReturnDocumentAsync(tenant, completed.ReturnId, completed.BusinessDate, cancellationToken);
        switch (document?.Status)
        {
            case "authorized": return ReturnNfeOutcome.Authorized;
            case "rejected": return ReturnNfeOutcome.Rejected;
            case null when await documents.SaleNfceCancelledAsync(tenant, completed.SaleId, cancellationToken):
                // The sale's NFC-e was cancelled at SEFAZ: fiscally the goods never left, and a
                // return NF-e cannot reference a cancelled note. The return still brings the stock
                // back and refunds the customer - that is the compensation (ADR-0016, step 5).
                LogOriginalCancelled(logger, completed.ReturnId, completed.SaleId);
                return ReturnNfeOutcome.OriginalCancelled;
            case null when completed.Consumer is null:
                // Recorded before the API required a consumer: there is no one to name on the NF-e.
                LogNoConsumer(logger, completed.ReturnId);
                return ReturnNfeOutcome.NoConsumer;
            case null:
                document = await NumberAndSignAsync(tenant, completed, completed.Consumer, cancellationToken);
                break;
        }

        return await TransmitAsync(tenant, document, cancellationToken);
    }

    private async Task<ReturnDocument> NumberAndSignAsync(
        TenantId tenant, ReturnCompletedV1 completed, ReturnCompletedV1.ConsumerData consumer, CancellationToken cancellationToken)
    {
        var uri = await documents.AuthorizedNfceOfSaleAsync(tenant, completed.SaleId, cancellationToken)
            ?? throw new ReturnNfeNotReadyException($"The NFC-e of sale {completed.SaleId} is not in the archive yet.");
        var original = XDocument.Parse(await archive.ReadAsync(uri, cancellationToken)
            ?? throw new ReturnNfeNotReadyException($"{uri} is indexed but not readable from the archive."));

        var emitter = ReturnNfeBuilder.EmitterOf(original);
        var a1 = vault.For(emitter.Cnpj) ?? throw new ReturnNfeNotReadyException($"The vault has no A1 for CNPJ {emitter.Cnpj}.");

        var lease = await numbers.LeaseAsync(tenant, emitter.Cnpj, ReturnNfeBuilder.Model, options.Series, CloudIssuer, 1, cancellationToken);
        var (nfe, key) = ReturnNfeBuilder.Build(new ReturnNfeRequest(
            emitter, options.Series, lease.Start, RandomNumberGenerator.GetInt32(10_000_000, 100_000_000),
            time.GetUtcNow().ToOffset(ReturnNfeBuilder.IssuedAtOf(original).Offset), options.Environment,
            new ReturnConsumer(consumer.Cpf, consumer.Name, new Address(
                consumer.Street, consumer.Number, consumer.District, consumer.CityCode, consumer.City, consumer.State, consumer.ZipCode)),
            original,
            [.. completed.Items.GroupBy(i => i.SaleLine).Select(g => new ReturnedNfceItem(g.Key, g.Sum(i => i.Quantity)))],
            string.Join(", ", completed.Items.Select(i => ReasonText.GetValueOrDefault(i.Reason, i.Reason)).Distinct())));
        var signed = NfeSigner.Sign(nfe, a1).Document.ToString(SaveOptions.DisableFormatting);

        var recorded = await documents.AddReturnDocumentAsync(tenant, completed.StoreId, completed.ReturnId, completed.BusinessDate, key, signed, cancellationToken);
        if (recorded.Key != key) LogNumberUnused(logger, key.Number, key.Series, emitter.Cnpj); // a concurrent delivery won: the number needs an inutilização
        return recorded;
    }

    private async Task<ReturnNfeOutcome> TransmitAsync(TenantId tenant, ReturnDocument document, CancellationToken cancellationToken)
    {
        var a1 = vault.For(document.Key.Cnpj) ?? throw new ReturnNfeNotReadyException($"The vault has no A1 for CNPJ {document.Key.Cnpj}.");
        var client = sefaz.For(document.Key.StateCode, a1, 55);
        var signed = document.PendingXml ?? throw new InvalidOperationException($"Return NF-e {document.Key} is {document.Status} with no XML to send.");

        if (document.Status == "indeterminate")
        {
            var consulted = await client.ConsultAsync(document.Key, cancellationToken);
            if (!consulted.Reached) throw new ReturnNfeNotReadyException($"SEFAZ unreachable to consult {document.Key}: {consulted.Reason}");
            if (consulted.Authorized) return await ArchiveAsync(tenant, document, signed, consulted, cancellationToken);
            if (consulted.StatusCode != SefazStatus.NotFound) return await RejectAsync(tenant, document, consulted, cancellationToken);
        }

        var answer = await client.AuthorizeAsync(signed, document.Key.Number, cancellationToken);
        if (!answer.Reached)
        {
            await documents.MarkAsync(tenant, document, "indeterminate", null, answer.Reason, cancellationToken: cancellationToken);
            throw new ReturnNfeNotReadyException($"No answer from SEFAZ for {document.Key}: {answer.Reason}");
        }

        if (SefazStatus.IsUnavailable(answer.StatusCode))
        {
            await documents.MarkAsync(tenant, document, "pending", answer.StatusCode, answer.Reason, cancellationToken: cancellationToken);
            throw new ReturnNfeNotReadyException($"SEFAZ is down ({answer.StatusCode}): {answer.Reason}");
        }

        if (SefazStatus.IsDuplicate(answer.StatusCode))
        {
            // It got there on an earlier attempt: its protocol is what the consultation returns.
            var consulted = await client.ConsultAsync(document.Key, cancellationToken);
            if (consulted.Authorized) return await ArchiveAsync(tenant, document, signed, consulted, cancellationToken);
        }

        return answer.Authorized
            ? await ArchiveAsync(tenant, document, signed, answer, cancellationToken)
            : await RejectAsync(tenant, document, answer, cancellationToken);
    }

    private async Task<ReturnNfeOutcome> ArchiveAsync(TenantId tenant, ReturnDocument document, string signed, SefazAnswer answer, CancellationToken cancellationToken)
    {
        var issuedAt = ReturnNfeBuilder.IssuedAtOf(XDocument.Parse(signed));
        var uri = await archive.StoreAsync(tenant, document.Key, issuedAt, NfeProc.Compose(signed, answer.RawXml), cancellationToken);
        await documents.MarkAsync(tenant, document, "authorized", answer.StatusCode, answer.Reason, answer.Protocol, uri, cancellationToken);
        return ReturnNfeOutcome.Authorized;
    }

    private async Task<ReturnNfeOutcome> RejectAsync(TenantId tenant, ReturnDocument document, SefazAnswer answer, CancellationToken cancellationToken)
    {
        await documents.MarkAsync(tenant, document, "rejected", answer.StatusCode, answer.Reason, cancellationToken: cancellationToken);
        LogRejected(logger, document.Key.Value, answer.StatusCode, answer.Reason);
        return ReturnNfeOutcome.Rejected;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Return {ReturnId} is of sale {SaleId}, whose NFC-e was cancelled: no return NF-e is due")]
    private static partial void LogOriginalCancelled(ILogger logger, Guid returnId, Guid saleId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Return {ReturnId} has no consumer: its NF-e cannot be issued")]
    private static partial void LogNoConsumer(ILogger logger, Guid returnId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "NF-e number {Number} of series {Series} for CNPJ {Cnpj} was taken and not used; it needs an inutilização")]
    private static partial void LogNumberUnused(ILogger logger, long number, int series, string cnpj);

    [LoggerMessage(Level = LogLevel.Error, Message = "SEFAZ rejected return NF-e {AccessKey}: {Status} {Reason}")]
    private static partial void LogRejected(ILogger logger, string accessKey, int status, string reason);
}

/// <summary>The document kept for five years: the signed NF-e with SEFAZ's protocol beside it (nfeProc).</summary>
public static class NfeProc
{
    public static string Compose(string signedNfe, string? sefazAnswer)
    {
        var protocol = sefazAnswer is null ? null : XElement.Parse(sefazAnswer).DescendantsAndSelf(NfceXmlBuilder.Ns + "protNFe").FirstOrDefault();
        if (protocol is null) return signedNfe;
        return new XElement(NfceXmlBuilder.Ns + "nfeProc", new XAttribute("versao", "4.00"), XElement.Parse(signedNfe, LoadOptions.PreserveWhitespace), protocol)
            .ToString(SaveOptions.DisableFormatting);
    }
}

/// <summary>Wolverine handler: the Fiscal container's queue receives ReturnCompletedV1 (C4: RabbitMQ → Fiscal).</summary>
public static class ReturnCompletedHandler
{
    /// <summary>
    /// "Not ready" is waiting, not failing: the store may be offline for days with the NFC-e
    /// still on it. Retried on a growing schedule, without end - a return NF-e is an
    /// obligation, so it waits in the queue rather than in a dead-letter nobody reads.
    /// </summary>
    public static void Configure(HandlerChain chain)
    {
        ArgumentNullException.ThrowIfNull(chain);
        chain.OnException<ReturnNfeNotReadyException>().ScheduleRetryIndefinitely(1.Minutes(), 5.Minutes(), 15.Minutes(), 1.Hours());
    }

    public static Task Handle(ReturnCompletedV1 completed, ReturnNfeIssuer issuer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(issuer);
        return issuer.IssueAsync(completed, cancellationToken);
    }
}
