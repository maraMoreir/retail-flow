using System.Globalization;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Fiscal;

/// <summary>
/// The fiscal category (ADR-0027): an NFC-e - with the consumer's CPF in it - leaves the
/// store only once it is authorised AND the cloud archive holds it, which is where the
/// five-year legal obligation is met. The store keeps a reprint window after that. The
/// archive index (key and where the XML is) stays: it is small and holds no personal data.
/// Anything not authorised - contingency pending, indeterminate, rejected - is not touched.
/// </summary>
internal sealed class FiscalRetention(LocalDatabase database, RetentionSettings settings) : IEdgeRetention
{
    public string Category => "fiscal";

    public async Task<RetentionResult> ApplyAsync(RetentionClock clock, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM fiscal_documents
            WHERE status = 'Authorized'
              AND access_key IN (SELECT access_key FROM fiscal_archive WHERE archived_at < $cutoff)
            """;
        command.Parameters.AddWithValue("$cutoff", (clock.Now - settings.ArchivedFiscal).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        return new RetentionResult(await command.ExecuteNonQueryAsync(cancellationToken));
    }
}
