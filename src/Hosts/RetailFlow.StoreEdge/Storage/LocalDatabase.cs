using Microsoft.Data.Sqlite;

namespace RetailFlow.StoreEdge.Storage;

/// <summary>
/// The tables one Edge component owns. SQLite has no schemas, so ownership is a table-name
/// prefix (ADR-0029): no component reads another's tables, and
/// <c>EdgeBoundaryTests</c> fails the build if one does.
/// </summary>
internal interface IEdgeSchema
{
    string Prefix { get; }

    string Ddl { get; }
}

/// <summary>
/// The store's local database (C4 "Banco local"): one SQLite file, encrypted at rest with
/// SQLCipher (ADR-0027) - in a store, the threat is the machine walking out of the door,
/// and an unencrypted file would hand over sales, cash figures and customer documents.
///
/// WAL mode, because the till writes while the sync worker reads; a busy timeout,
/// because SQLite has one writer and the alternative to waiting is failing a sale.
/// </summary>
internal sealed class LocalDatabase
{
    /// <summary>The longest a write waits for another writer before it fails, cleanly, as SQLITE_BUSY.</summary>
    public const int BusyTimeoutSeconds = 5;

    /// <summary>
    /// How long one SQLite step blocks on a lock before handing control back to
    /// Microsoft.Data.Sqlite's retry loop. Kept short: that loop only checks its clock
    /// between steps, so a long slice stacks on top of the command timeout (a 5s slice
    /// made the real wait up to ~10s - ADR-0030 chaos). Total wait is about
    /// <see cref="BusyTimeoutSeconds"/> plus one slice.
    /// </summary>
    public const int BusySliceMilliseconds = 250;

    private readonly string _connectionString;
    private readonly string _key;
    private readonly IReadOnlyList<IEdgeSchema> _schemas;

    static LocalDatabase() => SQLitePCL.Batteries_V2.Init();

    public LocalDatabase(string dataSource, string key, IEnumerable<IEdgeSchema> schemas)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _key = key;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dataSource,
            Password = key,       // SQLCipher: PRAGMA key on open
            Pooling = true,       // SQLCipher derives the key (PBKDF2) on every physical open; pooled connections keep it

            // Microsoft.Data.Sqlite retries SQLITE_BUSY on its own until the command timeout,
            // 30s by default, whatever busy_timeout says. A till frozen for half a minute is
            // worse than a refusal it can retry: this is the limit, busy_timeout only a slice of it.
            DefaultTimeout = BusyTimeoutSeconds,
        }.ToString();
        _schemas = [.. schemas];
    }

    public async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA busy_timeout = {BusySliceMilliseconds}; PRAGMA foreign_keys = ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    /// <summary>
    /// Closes this file's pooled connections, so the file can be deleted or replaced. Only
    /// this file's pool: SqliteConnection.ClearAllPools disposes every idle connection in the
    /// process, and one being handed out to another database at that instant arrives with
    /// its handle already disposed (ObjectDisposedException on the first command).
    /// </summary>
    public void ClearPool()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }

    /// <summary>Another file under the same key - for snapshots, which must be as unreadable as the original.</summary>
    public string ConnectionStringFor(string dataSource) =>
        new SqliteConnectionStringBuilder { DataSource = dataSource, Password = _key, Pooling = false }.ToString();

    public async Task EnsureCreatedAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using (var wal = connection.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode = WAL;";
            await wal.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var schema in _schemas)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = schema.Ddl;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
