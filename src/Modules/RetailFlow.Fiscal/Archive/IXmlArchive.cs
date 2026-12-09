using System.Globalization;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Fiscal.Archive;

/// <summary>
/// Five years of authorized XML (ADR-0006), in object storage rather than in Postgres: a
/// text column would bloat the table, ruin the cache and make backup and restore slow.
/// The database keeps the key, the protocol, the status and the object's address.
///
/// Write-once: storing the same key again with the same bytes is a no-op (a retried
/// archive job); with different bytes it is refused - the archive never silently
/// replaces a fiscal document.
/// </summary>
public interface IXmlArchive
{
    Task<string> StoreAsync(TenantId tenant, AccessKey key, DateTimeOffset issuedAt, string xml, CancellationToken cancellationToken = default);

    /// <summary>Any other fiscal XML (an event, an inutilização) at a path of <see cref="ArchivePath"/>; write-once like the documents.</summary>
    Task<string> StoreAtAsync(string path, string xml, CancellationToken cancellationToken = default);

    Task<string?> ReadAsync(string path, CancellationToken cancellationToken = default);
}

public static class ArchivePath
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(5 * 366);

    /// <summary><c>{tenant}/{cnpj}/{yyyy}/{MM}/{chave}.xml</c> - by issuer and month, as an audit asks for it.</summary>
    public static string For(TenantId tenant, AccessKey key, DateTimeOffset issuedAt) =>
        string.Create(CultureInfo.InvariantCulture, $"{tenant.Value}/{key.Cnpj}/{issuedAt:yyyy}/{issuedAt:MM}/{key.Value}.xml");

    /// <summary>An event next to its document: <c>{chave}-{tpEvento}-{nSeqEvento}.xml</c> (the cancellation is 110111-01).</summary>
    public static string ForEvent(TenantId tenant, AccessKey key, DateTimeOffset issuedAt, string eventType, int sequence) =>
        string.Create(CultureInfo.InvariantCulture, $"{tenant.Value}/{key.Cnpj}/{issuedAt:yyyy}/{issuedAt:MM}/{key.Value}-{eventType}-{sequence:00}.xml");

    /// <summary>An inutilização under the issuer and the month it was requested, named by its Id.</summary>
    public static string ForInutilization(TenantId tenant, string cnpj, DateTimeOffset requestedAt, string inutilizationId) =>
        string.Create(CultureInfo.InvariantCulture, $"{tenant.Value}/{cnpj}/{requestedAt:yyyy}/{requestedAt:MM}/inut-{inutilizationId}.xml");
}

public sealed class ArchiveConflictException(string path)
    : InvalidOperationException($"{path} already holds a different document; fiscal XML is never replaced.");
