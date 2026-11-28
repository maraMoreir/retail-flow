using RetailFlow.Telemetry;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;
using Microsoft.Data.Sqlite;
using RetailFlow.Fiscal.Issuance;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.Fiscal.Signing;
using RetailFlow.Fiscal.Taxation;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Fiscal;

/// <summary>The store's fiscal identity and the NFC-e parameters - configuration, never code.</summary>
internal sealed class FiscalSettings
{
    public string Cnpj { get; init; } = "12345678000195";
    public string Name { get; init; } = "LOJA DEMO LTDA";
    public string StateRegistration { get; init; } = "123456789110";
    public int Crt { get; init; } = 3;
    public string State { get; init; } = "SP";
    public int StateCode { get; init; } = 35;
    public int CityCode { get; init; } = 3550308;
    public string City { get; init; } = "Sao Paulo";
    public string Street { get; init; } = "Rua A";
    public string Number { get; init; } = "100";
    public string District { get; init; } = "Centro";
    public string ZipCode { get; init; } = "01001000";
    public int Series { get; init; } = 1;
    public int Environment { get; init; } = NfceDocument.Homologation;
    public int CscId { get; init; } = 1;

    /// <summary>The taxpayer's CSC. A secret: from the OS secret store or environment, never the repository.</summary>
    public string Csc { get; init; } = string.Empty;

    public Uri QrCodePortal { get; init; } = new("https://www.homologacao.nfce.fazenda.sp.gov.br/qrcode");
    public Uri ConsultationUrl { get; init; } = new("https://www.homologacao.nfce.fazenda.sp.gov.br/consulta");
    public string CertificateThumbprint { get; init; } = string.Empty;
    public int SefazTimeoutSeconds { get; init; } = 5;
    public TaxRegime Regime { get; init; } = TaxRegime.Normal;
    public PisCofinsRegime PisCofinsRegime { get; init; } = PisCofinsRegime.NonCumulative;

    public Emitter Emitter => new(Cnpj, Name, StateRegistration, Crt,
        new Address(Street, Number, District, CityCode, City, State, ZipCode), StateCode);

    public StoreTaxProfile TaxProfile => new(State, Regime, PisCofinsRegime);
}

/// <summary>Where the A1 certificate comes from: the OS store in a store, a throwaway one in tests.</summary>
internal interface ICertificateSource
{
    X509Certificate2 Certificate();
}

internal sealed class OsStoreCertificate(FiscalSettings settings) : ICertificateSource
{
    public X509Certificate2 Certificate()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates.Find(X509FindType.FindByThumbprint, settings.CertificateThumbprint, validOnly: true) is [var cert, ..]
            ? cert
            : throw new InvalidOperationException($"A1 certificate {settings.CertificateThumbprint} not found in LocalMachine\\My.");
    }
}

/// <summary>
/// The fiscal documents this store issued, with their state. Written before every SEFAZ
/// call: a document the process died holding is found again and reconciled, never
/// forgotten and re-issued under a new number.
/// </summary>
internal sealed class EdgeFiscalDocuments(LocalDatabase database)
{
    private static readonly string[] Open =
        [nameof(FiscalDocumentStatus.AwaitingAuthorization), nameof(FiscalDocumentStatus.Indeterminate),
         nameof(FiscalDocumentStatus.PendingTransmission), nameof(FiscalDocumentStatus.Superseded)];

    public async Task SaveAsync(FiscalDocument document, SqliteTransaction? transaction = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var owned = transaction is null ? await database.OpenAsync(cancellationToken) : null;
        try
        {
            var connection = transaction?.Connection ?? owned!;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO fiscal_documents (access_key, sale_id, issued_at, status, follow_up, protocol, superseded_by, last_status, last_reason, signed_xml)
                VALUES ($k, $sale, $at, $status, $follow, $prot, $sup, $code, $reason, $xml)
                ON CONFLICT (access_key) DO UPDATE SET status = $status, follow_up = $follow, protocol = $prot,
                    superseded_by = $sup, last_status = $code, last_reason = $reason
                """;
            command.Parameters.AddWithValue("$k", document.Key.Value);
            command.Parameters.AddWithValue("$sale", document.SaleId.ToString());
            command.Parameters.AddWithValue("$at", document.IssuedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$status", document.Status.ToString());
            command.Parameters.AddWithValue("$follow", document.FollowUp.ToString());
            command.Parameters.AddWithValue("$prot", (object?)document.Protocol ?? DBNull.Value);
            command.Parameters.AddWithValue("$sup", (object?)document.SupersededBy?.Value ?? DBNull.Value);
            command.Parameters.AddWithValue("$code", (object?)document.LastStatusCode ?? DBNull.Value);
            command.Parameters.AddWithValue("$reason", (object?)document.LastReason ?? DBNull.Value);
            command.Parameters.AddWithValue("$xml", document.SignedXml);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            if (owned is not null) await owned.DisposeAsync();
        }
    }

    public Task<IReadOnlyList<FiscalDocument>> OfSaleAsync(Guid saleId, CancellationToken cancellationToken = default) =>
        QueryAsync("WHERE sale_id = $p", saleId.ToString(), cancellationToken);

    /// <summary>Everything SEFAZ has not settled yet, oldest first.</summary>
    public Task<IReadOnlyList<FiscalDocument>> UnsettledAsync(CancellationToken cancellationToken = default) =>
        QueryAsync($"WHERE status IN ({string.Join(", ", Open.Select(s => $"'{s}'"))}) OR follow_up <> 'None'", null, cancellationToken);

    /// <summary>Authorised documents the cloud archive does not hold yet, oldest first.</summary>
    public Task<IReadOnlyList<FiscalDocument>> UnarchivedAsync(int limit, CancellationToken cancellationToken = default) =>
        QueryAsync(
            $"WHERE status = '{nameof(FiscalDocumentStatus.Authorized)}' AND access_key NOT IN (SELECT access_key FROM fiscal_archive)",
            null, cancellationToken, limit);

    public async Task MarkArchivedAsync(AccessKey key, string xmlUri, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO fiscal_archive (access_key, archived_at, xml_uri) VALUES ($k, $at, $uri) ON CONFLICT (access_key) DO NOTHING";
        command.Parameters.AddWithValue("$k", key.Value);
        command.Parameters.AddWithValue("$at", at.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$uri", xmlUri);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<FiscalDocument>> QueryAsync(string where, string? parameter, CancellationToken cancellationToken, int? limit = null)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT access_key, sale_id, issued_at, signed_xml, status, follow_up, protocol, superseded_by, last_status, last_reason " +
                              $"FROM fiscal_documents {where} ORDER BY issued_at" + (limit is int n ? " LIMIT " + n.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty);
        if (parameter is not null) command.Parameters.AddWithValue("$p", parameter);

        var documents = new List<FiscalDocument>();
        await using var r = await command.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            documents.Add(FiscalDocument.Restore(
                AccessKey.Parse(r.GetString(0)), Guid.Parse(r.GetString(1)),
                DateTimeOffset.Parse(r.GetString(2), System.Globalization.CultureInfo.InvariantCulture), r.GetString(3),
                Enum.Parse<FiscalDocumentStatus>(r.GetString(4)), Enum.Parse<FollowUp>(r.GetString(5)),
                r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : AccessKey.Parse(r.GetString(7)),
                r.IsDBNull(8) ? null : r.GetInt32(8), r.IsDBNull(9) ? null : r.GetString(9)));
        }

        return documents;
    }
}

/// <summary>What the till prints: the document and its QR Code.</summary>
internal sealed record IssuedReceipt(FiscalDocument Document, string QrCode, string ConsultationUrl);

/// <summary>
/// C4 "NFC-e Emitter": builds the NFC-e for a completed sale, takes the number from the
/// local range, signs it with the A1, adds the QR Code, persists it and runs the issuance
/// flow - normal or contingency, as the Contingency Controller and SEFAZ decide.
/// </summary>
internal sealed class NfceEmitter(
    FiscalSettings settings,
    NumberRangeStore numbers,
    ICertificateSource certificates,
    ISefazClient sefaz,
    ContingencyController contingency,
    EdgeFiscalDocuments documents,
    TimeProvider time)
{
    public async Task<IssuedReceipt> IssueAsync(
        Guid saleId, IReadOnlyList<NfceItem> items, IReadOnlyList<NfcePayment> payments, decimal change, string? consumerCpf,
        CancellationToken cancellationToken = default)
    {
        using var certificate = certificates.Certificate();
        var issuedAt = time.GetLocalNow();
        var qrCodes = new Dictionary<string, string>();

        async Task<FiscalDocument> Sign(EmissionMode mode, long number)
        {
            var doc = new NfceDocument(
                settings.Emitter, settings.Series, number, Random.Shared.Next(10_000_000, 99_999_999), issuedAt, mode, settings.Environment,
                items, payments, change, consumerCpf, mode == EmissionMode.OfflineContingency ? issuedAt : null);
            var signed = NfeSigner.Sign(NfceXmlBuilder.Build(doc), certificate);
            var qr = mode == EmissionMode.OfflineContingency
                ? NfceQrCode.Offline(settings.QrCodePortal, doc.Key, settings.Environment, issuedAt, doc.Total, signed.DigestValue, settings.CscId, settings.Csc)
                : NfceQrCode.Online(settings.QrCodePortal, doc.Key, settings.Environment, settings.CscId, settings.Csc);
            qrCodes[doc.Key.Value] = qr;

            // infNFeSupl sits between infNFe and the signature, outside what is signed.
            var root = signed.Document.Root!;
            var signature = root.Elements().Last();
            signature.AddBeforeSelf(new XElement(NfceXmlBuilder.Ns + "infNFeSupl",
                new XElement(NfceXmlBuilder.Ns + "qrCode", new XCData(qr)),
                new XElement(NfceXmlBuilder.Ns + "urlChave", settings.ConsultationUrl.ToString())));

            var document = new FiscalDocument(doc.Key, saleId, issuedAt, signed.Document.ToString(SaveOptions.DisableFormatting));
            await documents.SaveAsync(document, null, cancellationToken); // before any SEFAZ call
            return document;
        }

        async Task<long> Next() => await numbers.TakeAsync(NfceDocument.Model, settings.Series, cancellationToken)
            ?? throw new FiscalNumbersExhaustedException(settings.Series);

        var issuance = new IssuanceService(
            sefaz, Next, () => contingency.Current == EmissionType.OfflineContingency,
            ok => { if (ok) contingency.RecordSefazSuccess(); else contingency.RecordSefazFailure(); });

        var outcome = await issuance.IssueAsync(Sign, cancellationToken);
        await documents.SaveAsync(outcome.Printed, null, cancellationToken);
        if (outcome.Superseded is not null) await documents.SaveAsync(outcome.Superseded, null, cancellationToken);
        BusinessMetrics.FiscalDocumentIssued(outcome.Printed.IsContingency ? "contingency" : "normal", outcome.Printed.Status.ToString());

        return new IssuedReceipt(outcome.Printed, qrCodes[outcome.Printed.Key.Value], settings.ConsultationUrl.ToString());
    }
}

/// <summary>No number left in any leased range: the store cannot issue until the sync worker leases more.</summary>
internal sealed class FiscalNumbersExhaustedException(int series)
    : InvalidOperationException($"No NFC-e number left for series {series}; a new range must be leased.");
