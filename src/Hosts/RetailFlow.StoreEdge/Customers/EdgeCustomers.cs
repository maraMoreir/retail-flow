using Microsoft.Data.Sqlite;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Customers;

internal sealed class CustomersSchema : IEdgeSchema
{
    public string Prefix => "customer_";

    public string Ddl => """
        CREATE TABLE IF NOT EXISTS customer_cards (
            document     TEXT PRIMARY KEY,
            customer_id  TEXT NOT NULL,
            code         TEXT NOT NULL,
            name         TEXT NOT NULL,
            cached_at    TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS customer_cards_age_ix ON customer_cards (cached_at);
        """;
}

/// <summary>A customer as the till sees one: enough for a name on the receipt.</summary>
internal sealed record CustomerCard(Guid CustomerId, string Code, string Name);

/// <summary>
/// The store's customer cache (ADR-0027: "réplica de cliente - expurgo agressivo: some
/// quando a venda fecha"). Filled one lookup at a time, never from a dump; a card leaves
/// with the sale it was looked up for, and by age when no sale came. It exists only so a
/// sale that started online can finish offline with the customer it began with.
///
/// The CPF is the key here, in the clear, deliberately: the till already typed it and the
/// NFC-e will print it, the file is SQLCipher-encrypted, and the row lives minutes. A
/// keyed hash would need its key on this same machine - no protection, more machinery.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "One store, injected; the transactional write just happens not to need the connection factory.")]
internal sealed class EdgeCustomers(LocalDatabase database)
{
    public async Task<CustomerCard?> GetAsync(string document, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT customer_id, code, name FROM customer_cards WHERE document = $d";
        command.Parameters.AddWithValue("$d", document);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new CustomerCard(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2))
            : null;
    }

    public async Task RememberAsync(string document, CustomerCard card, DateTimeOffset at, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(card);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO customer_cards (document, customer_id, code, name, cached_at) VALUES ($d, $id, $code, $name, $at)
            ON CONFLICT (document) DO UPDATE SET customer_id = excluded.customer_id, code = excluded.code, name = excluded.name, cached_at = excluded.cached_at
            """;
        command.Parameters.AddWithValue("$d", document);
        command.Parameters.AddWithValue("$id", card.CustomerId.ToString());
        command.Parameters.AddWithValue("$code", card.Code);
        command.Parameters.AddWithValue("$name", card.Name);
        command.Parameters.AddWithValue("$at", Stamp(at));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Drops a card - the cloud no longer knows the customer (erased, say).</summary>
    public async Task ForgetAsync(string document, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM customer_cards WHERE document = $d";
        command.Parameters.AddWithValue("$d", document);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Drops a card inside the transaction that closes the sale it was looked up for.</summary>
    public async Task ForgetAsync(string document, SqliteTransaction transaction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM customer_cards WHERE document = $d";
        command.Parameters.AddWithValue("$d", document);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Cards no sale came for, older than <paramref name="cutoff"/>.</summary>
    public async Task<int> PurgeAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM customer_cards WHERE cached_at < $cutoff";
        command.Parameters.AddWithValue("$cutoff", Stamp(cutoff));
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
}
