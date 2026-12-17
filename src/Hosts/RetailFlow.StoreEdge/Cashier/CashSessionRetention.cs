using RetailFlow.Cashier;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Cashier;

/// <summary>
/// The transaction category for cash sessions (ADR-0027). A session is needed at the store
/// while it is open or being counted, and its closing reaches the cloud through the outbox.
/// It leaves once it is closed, its closing was enqueued before the sync horizon (so the
/// cloud has it), and it is older than <see cref="RetentionSettings.Transactions"/>. An open
/// session never leaves, however old - that is a forgotten till, not old data.
/// </summary>
internal sealed class CashSessionRetention(LocalDatabase database, RetentionSettings settings) : IEdgeRetention
{
    public string Category => "cash_sessions";

    public async Task<RetentionResult> ApplyAsync(RetentionClock clock, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        var window = clock.Now - settings.Transactions;
        await using var connection = await database.OpenAsync(cancellationToken);

        var leaving = new List<string>();
        await using (var closed = connection.CreateCommand())
        {
            closed.CommandText = "SELECT id, document FROM cash_sessions WHERE status IN ('Closed', 'Reconciled')";
            await using var reader = await closed.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var snapshot = EdgeJson.Read<CashSessionSnapshot>(reader.GetString(1));
                if (snapshot.ClosedAt is { } at && at < clock.SyncedBefore && at < window) leaving.Add(reader.GetString(0));
            }
        }

        var purged = 0;
        foreach (var id in leaving)
        {
            await using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM cash_sessions WHERE id = $id AND status IN ('Closed', 'Reconciled')";
            delete.Parameters.AddWithValue("$id", id);
            purged += await delete.ExecuteNonQueryAsync(cancellationToken);
        }

        return new RetentionResult(purged);
    }
}
