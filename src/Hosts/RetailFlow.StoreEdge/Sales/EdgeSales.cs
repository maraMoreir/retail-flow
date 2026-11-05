using Microsoft.Data.Sqlite;
using RetailFlow.Sales;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.StoreEdge.Sales;

internal sealed class SalesSchema : IEdgeSchema
{
    public string Prefix => "sales_";

    public string Ddl => """
        CREATE TABLE IF NOT EXISTS sales_sales (
            id            TEXT PRIMARY KEY,
            register      TEXT NOT NULL,
            business_date TEXT NOT NULL,
            sequence      INTEGER NOT NULL,
            document      TEXT NOT NULL,
            response      TEXT NOT NULL,
            UNIQUE (register, business_date, sequence)
        );
        CREATE TABLE IF NOT EXISTS sales_sequences (
            register  TEXT PRIMARY KEY,
            next      INTEGER NOT NULL
        );
        """;
}

/// <summary>
/// The Store Edge's sales: the aggregate as a document, plus the response the till got,
/// so a till that resends the same sale id gets the same answer instead of a second sale.
/// The register's sequence is the edge's to hand out - one place, no coordination.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "One store, injected; the transactional writes just happen not to need the connection factory.")]
internal sealed class EdgeSales(LocalDatabase database)
{
    public async Task<long> NextSequenceAsync(RegisterId register, SqliteTransaction transaction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO sales_sequences (register, next) VALUES ($r, 2)
            ON CONFLICT (register) DO UPDATE SET next = next + 1
            RETURNING next - 1
            """;
        command.Parameters.AddWithValue("$r", register.Value);
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task AddAsync(Sale sale, string responseJson, SqliteTransaction transaction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sale);
        ArgumentNullException.ThrowIfNull(transaction);
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO sales_sales (id, register, business_date, sequence, document, response)
            VALUES ($id, $r, $d, $s, $doc, $resp)
            """;
        command.Parameters.AddWithValue("$id", sale.Id.Value.ToString());
        command.Parameters.AddWithValue("$r", sale.Register.Value);
        command.Parameters.AddWithValue("$d", sale.BusinessDate.ToString());
        command.Parameters.AddWithValue("$s", sale.Sequence);
        command.Parameters.AddWithValue("$doc", EdgeJson.Write(sale.ToSnapshot()));
        command.Parameters.AddWithValue("$resp", responseJson);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<string?> ResponseOfAsync(Guid saleId, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT response FROM sales_sales WHERE id = $id";
        command.Parameters.AddWithValue("$id", saleId.ToString());
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task<Sale?> GetAsync(Guid saleId, CancellationToken cancellationToken = default)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT document FROM sales_sales WHERE id = $id";
        command.Parameters.AddWithValue("$id", saleId.ToString());
        return await command.ExecuteScalarAsync(cancellationToken) is string json ? Sale.Restore(EdgeJson.Read<SaleSnapshot>(json)) : null;
    }
}
