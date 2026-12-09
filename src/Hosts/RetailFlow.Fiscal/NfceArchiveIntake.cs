using System.Xml;
using System.Xml.Linq;
using RetailFlow.Fiscal.Archive;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Signing;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Fiscal.Host;

/// <summary>What the Store Edge sends once SEFAZ authorised one of its NFC-e.</summary>
public sealed record NfceUpload(Guid StoreId, string AccessKey, Guid SaleId, DateTimeOffset IssuedAt, string Protocol, string Xml);

public enum IntakeOutcome
{
    Archived,
    Invalid,
    Conflict,
}

public sealed record IntakeVerdict(IntakeOutcome Outcome, string? XmlUri = null, string? Reason = null);

/// <summary>
/// Brings an authorised NFC-e from the store into the five-year archive (ADR-0006) and the
/// cloud index. The return NF-e is built from this copy (ADR-0017), so it is checked before
/// it is kept: the key is well formed and is the one the document carries, and the
/// signature still verifies - a document altered after signing is refused, not archived.
///
/// Idempotent: the store resends until it gets an answer, and the same bytes again are a
/// no-op. Different bytes under a key already archived are a conflict - never a replacement.
/// </summary>
public sealed class NfceArchiveIntake(IXmlArchive archive, FiscalDocumentStore documents)
{
    public async Task<IntakeVerdict> AcceptAsync(TenantId tenant, NfceUpload upload, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        if (upload.StoreId == Guid.Empty || upload.SaleId == Guid.Empty) return Invalid("store and sale are required");
        if (string.IsNullOrWhiteSpace(upload.Protocol) || upload.Protocol.Length > 15) return Invalid("an authorised NFC-e carries its protocol");

        AccessKey key;
        XDocument document;
        try
        {
            key = AccessKey.Parse(upload.AccessKey);
            document = XDocument.Parse(upload.Xml, LoadOptions.PreserveWhitespace);
        }
        catch (Exception ex) when (ex is FormatException or XmlException or ArgumentException)
        {
            return Invalid(ex.Message);
        }

        if (key.Model != NfceDocument.Model) return Invalid($"model {key.Model} is not an NFC-e");
        var id = (string?)document.Root?.Element(NfceXmlBuilder.Ns + "infNFe")?.Attribute("Id");
        if (id != "NFe" + key.Value) return Invalid("the document does not carry this access key");
        if (!NfeSigner.Verify(document)) return Invalid("the signature does not verify");

        try
        {
            var uri = await archive.StoreAsync(tenant, key, upload.IssuedAt, upload.Xml, cancellationToken);
            await documents.RecordAuthorizedNfceAsync(tenant, upload.StoreId, key, upload.SaleId, upload.IssuedAt, upload.Protocol, uri, cancellationToken);
            return new IntakeVerdict(IntakeOutcome.Archived, uri);
        }
        catch (ArchiveConflictException ex)
        {
            return new IntakeVerdict(IntakeOutcome.Conflict, Reason: ex.Message);
        }

        static IntakeVerdict Invalid(string reason) => new(IntakeOutcome.Invalid, Reason: reason);
    }
}

internal static class NfceArchiveEndpoints
{
    public static IEndpointRouteBuilder MapNfceArchiveEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/fiscal/v1/documents", async (NfceUpload upload, HttpContext http, NfceArchiveIntake intake, IConfiguration configuration, CancellationToken ct) =>
        {
            // A store archives its own documents: the store comes from the device token.
            if (DeviceAuthentication.StoreOf(http.User) != upload.StoreId)
            {
                return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "fiscal.store_mismatch", detail: "A device archives its own store's documents only.");
            }

            var tenant = TenantId.From(configuration.GetValue<Guid?>("Tenancy:TenantId")
                ?? throw new InvalidOperationException("Missing required configuration: Tenancy:TenantId."));

            var verdict = await intake.AcceptAsync(tenant, upload, ct);
            return verdict.Outcome switch
            {
                IntakeOutcome.Archived => Results.Ok(new { xmlUri = verdict.XmlUri }),
                IntakeOutcome.Conflict => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "fiscal.archive_conflict", detail: verdict.Reason),
                _ => Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "fiscal.invalid_document", detail: verdict.Reason),
            };
        }).RequireAuthorization(DeviceAuthentication.Policy);

        return app;
    }
}
