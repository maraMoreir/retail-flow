using System.Globalization;
using Microsoft.Data.Sqlite;
using RetailFlow.Returns;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Returns;

internal sealed class ReturnsSchema : IEdgeSchema
{
    public string Prefix => "returns_";

    // Amounts and quantities as text: SQLite's REAL is a double, and a refund is to the cent.
    public string Ddl => """
        CREATE TABLE IF NOT EXISTS returns_returns (
            id        TEXT PRIMARY KEY,
            sale_id   TEXT NOT NULL,
            response  TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS returns_items (
            return_id TEXT NOT NULL,
            sale_id   TEXT NOT NULL,
            sale_line INTEGER NOT NULL,
            quantity  TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS returns_items_sale_ix ON returns_items (sale_id);
        CREATE TABLE IF NOT EXISTS returns_refunds (
            return_id     TEXT NOT NULL,
            sale_id       TEXT NOT NULL,
            payment_index INTEGER NOT NULL,
            amount        TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS returns_refunds_sale_ix ON returns_refunds (sale_id);
        CREATE TABLE IF NOT EXISTS returns_exchanges (
            id        TEXT PRIMARY KEY,
            response  TEXT NOT NULL
        );
        -- When retention first saw each return or exchange (ADR-0027): never earlier than it happened.
        CREATE TABLE IF NOT EXISTS returns_recorded (
            id          TEXT PRIMARY KEY,
            recorded_at TEXT NOT NULL
        );
        """;
}

/// <summary>
/// The returns done at this store's counters: what each one took from its sale, by line
/// and by tender, so the next return of the same sale - minutes later, still offline -
/// cannot take it again (ADR-0017: "return of a return" is an invariant). The response the
/// till got is kept, so a till that resends the same return id gets the same answer.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "One store, injected; the transactional reads and writes just happen not to need the connection factory.")]
internal sealed class EdgeReturns(LocalDatabase database)
{
    public async Task<string?> ResponseOfAsync(Guid returnId, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT response FROM returns_returns WHERE id = $id";
        command.Parameters.AddWithValue("$id", returnId.ToString());
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    /// <summary>The answer an exchange got: the till retrying it gets the same, never a second exchange.</summary>
    public async Task<string?> ExchangeResponseOfAsync(Guid exchangeId, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT response FROM returns_exchanges WHERE id = $id";
        command.Parameters.AddWithValue("$id", exchangeId.ToString());
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public Task AddExchangeAsync(Guid exchangeId, string responseJson, SqliteTransaction transaction, CancellationToken cancellationToken = default) =>
        ExecuteAsync(transaction, "INSERT INTO returns_exchanges (id, response) VALUES ($id, $r)", [("$id", exchangeId.ToString()), ("$r", responseJson)], cancellationToken);

    /// <summary>
    /// What earlier returns took from the sale. Read while holding the sale's
    /// <see cref="ReturnLocks"/>: nobody records a return of it between this read and the write.
    /// </summary>
    public async Task<ReturnHistory> HistoryAsync(Guid saleId, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return new ReturnHistory(
            await SumAsync(connection, "SELECT sale_line, quantity FROM returns_items WHERE sale_id = $s", saleId, cancellationToken),
            await SumAsync(connection, "SELECT payment_index, amount FROM returns_refunds WHERE sale_id = $s", saleId, cancellationToken));
    }

    /// <summary>
    /// The completed return, as items and as its refund plan - each share counts against its
    /// tender whether the acquirer confirmed it or not: an unconfirmed card refund is still
    /// owed to the customer, never available to a second return.
    /// </summary>
    public async Task AddAsync(Return completed, string responseJson, SqliteTransaction transaction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(completed);
        ArgumentNullException.ThrowIfNull(transaction);
        var id = completed.Id.Value.ToString();
        var sale = completed.SaleId.ToString();

        await ExecuteAsync(transaction, "INSERT INTO returns_returns (id, sale_id, response) VALUES ($id, $s, $r)",
            [("$id", id), ("$s", sale), ("$r", responseJson)], cancellationToken);
        foreach (var item in completed.Items)
        {
            await ExecuteAsync(transaction, "INSERT INTO returns_items (return_id, sale_id, sale_line, quantity) VALUES ($id, $s, $l, $q)",
                [("$id", id), ("$s", sale), ("$l", item.SaleLine), ("$q", item.Quantity.Value.ToString(CultureInfo.InvariantCulture))], cancellationToken);
        }

        foreach (var share in completed.RefundPlan())
        {
            await ExecuteAsync(transaction, "INSERT INTO returns_refunds (return_id, sale_id, payment_index, amount) VALUES ($id, $s, $p, $a)",
                [("$id", id), ("$s", sale), ("$p", share.PaymentIndex), ("$a", share.Amount.Amount.ToString(CultureInfo.InvariantCulture))], cancellationToken);
        }
    }

    private static async Task<Dictionary<int, decimal>> SumAsync(SqliteConnection connection, string sql, Guid saleId, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$s", saleId.ToString());
        var sums = new Dictionary<int, decimal>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = reader.GetInt32(0);
            sums[key] = sums.GetValueOrDefault(key) + decimal.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
        }

        return sums;
    }

    private static async Task ExecuteAsync(SqliteTransaction transaction, string sql, (string Name, object Value)[] parameters, CancellationToken cancellationToken)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
