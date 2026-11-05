using Microsoft.Data.Sqlite;

namespace RetailFlow.StoreEdge.Storage;

/// <summary>
/// The store's local database (C4 "Banco local", SQLite): pending sales, the local
/// outbox, the leased fiscal number ranges and the ERP replica. It is what lets the
/// store keep selling with the link down.
///
/// WAL mode, because the till writes while the sync worker reads; and a busy timeout,
/// because SQLite has one writer and the alternative to waiting is failing a sale.
/// </summary>
internal sealed class LocalDatabase(string connectionString)
{
    private const string Schema = """
        PRAGMA journal_mode = WAL;

        CREATE TABLE IF NOT EXISTS outbox (
            id            INTEGER PRIMARY KEY AUTOINCREMENT,
            tenant_id     TEXT NOT NULL,
            aggregate_id  TEXT NOT NULL,
            type          TEXT NOT NULL,
            payload       TEXT NOT NULL,
            trace_parent  TEXT,
            occurred_at   TEXT NOT NULL,
            attempts      INTEGER NOT NULL DEFAULT 0,
            last_error    TEXT,
            confirmed_at  TEXT
        );
        CREATE INDEX IF NOT EXISTS outbox_pending_ix ON outbox (id) WHERE confirmed_at IS NULL;

        CREATE TABLE IF NOT EXISTS number_ranges (
            device_id  TEXT NOT NULL,
            model      INTEGER NOT NULL,
            series     INTEGER NOT NULL,
            range_start INTEGER NOT NULL,
            range_end  INTEGER NOT NULL,
            next       INTEGER NOT NULL,
            PRIMARY KEY (device_id, model, series, range_start),
            CHECK (range_start <= range_end),
            CHECK (next BETWEEN range_start AND range_end + 1)
        );

        CREATE TABLE IF NOT EXISTS tef_transactions (
            idempotency_key   TEXT PRIMARY KEY,
            acquirer_nsu      TEXT NOT NULL,
            concentrator_id   TEXT NOT NULL,
            authorization_code TEXT,
            amount            TEXT NOT NULL,
            authorized_at     TEXT NOT NULL,
            UNIQUE (acquirer_nsu, concentrator_id)
        );
        """;

    public async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = Schema;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
