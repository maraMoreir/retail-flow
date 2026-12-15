using System.Data;
using System.Data.Common;
using Npgsql;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Platform.Tenancy;

/// <summary>
/// Connections for row-level security (ADR-0014).
///
/// The application connects as a role that is neither superuser nor table owner
/// (<c>ConnectionStrings:PostgresApp</c>), so the policies bind it. Business data goes
/// through PgBouncer in transaction pooling (ADR-0011), where a session-level <c>SET</c>
/// would follow the server connection into somebody else's transaction - so the tenant is
/// set with <c>SET LOCAL</c> inside every transaction, and dies with it. A statement run
/// without one sees and writes nothing: the policies fail closed.
///
/// Without <c>PostgresApp</c> (a single-tenant deployment) the same code runs on the owner
/// connection, where RLS does not bind: isolation is then the explicit filters only.
///
/// <see cref="ForRead"/> goes to a read replica when <c>ConnectionStrings:PostgresRead</c> is set
/// (ADR-0010) - the same application role, the same policies, a physical copy a little behind.
/// Only reads that can be a moment late use it; without it they read the primary.
///
/// <see cref="System"/> is the owner connection, for what deliberately spans tenants:
/// schema, and lookups that find the tenant (an enrollment token names its own tenant).
/// Every use of it is a decision, not a default.
/// </summary>
public sealed class TenantDatabase : IAsyncDisposable
{
    public const string AppConnectionName = "PostgresApp";
    public const string ReadConnectionName = "PostgresRead";
    public const string Setting = "app.tenant_id";

    private readonly Lazy<NpgsqlDataSource> _app;
    private readonly Lazy<NpgsqlDataSource> _read;
    private readonly Lazy<NpgsqlDataSource> _system;

    public TenantDatabase(string ownerConnectionString, string? appConnectionString, string? readConnectionString = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerConnectionString);
        OwnerConnectionString = ownerConnectionString;
        Enforced = !string.IsNullOrWhiteSpace(appConnectionString);
        AppConnectionString = Enforced ? appConnectionString! : ownerConnectionString;
        _app = new(() => NpgsqlDataSource.Create(AppConnectionString));
        ReadsFromReplica = !string.IsNullOrWhiteSpace(readConnectionString);
        _read = ReadsFromReplica ? new(() => NpgsqlDataSource.Create(readConnectionString!)) : _app;
        _system = new(() => NpgsqlDataSource.Create(ownerConnectionString));
    }

    public string OwnerConnectionString { get; }

    /// <summary>What the application's DbContexts and commands connect with.</summary>
    public string AppConnectionString { get; }

    /// <summary>True when the application runs as the restricted role, so RLS binds it.</summary>
    public bool Enforced { get; }

    /// <summary>True when <see cref="ForRead"/> goes to a replica rather than the primary.</summary>
    public bool ReadsFromReplica { get; }

    public NpgsqlDataSource System => _system.Value;

    public TenantSource For(TenantId tenant) => new(_app.Value, tenant);

    /// <summary>
    /// A tenant's reads that may be a moment behind the primary: on the replica when there is
    /// one. Never for a read that must see the caller's own write, nor for anything that writes.
    /// </summary>
    public TenantSource ForRead(TenantId tenant) => new(_read.Value, tenant);

    /// <summary>The statement that scopes the current transaction. A Guid has no quotes to escape.</summary>
    public static string SetLocal(TenantId tenant) => $"SET LOCAL {Setting} = '{tenant.Value:D}'";

    public async ValueTask DisposeAsync()
    {
        if (_app.IsValueCreated) await _app.Value.DisposeAsync();
        if (ReadsFromReplica && _read.IsValueCreated) await _read.Value.DisposeAsync();
        if (_system.IsValueCreated) await _system.Value.DisposeAsync();
    }
}

/// <summary>One tenant's view of the database: every command and transaction it opens is scoped.</summary>
public sealed class TenantSource(NpgsqlDataSource source, TenantId tenant)
{
    public TenantId Tenant { get; } = tenant;

    /// <summary>A single statement in its own transaction, the tenant set first - the shape of an autocommit command.</summary>
    public TenantCommand CreateCommand(string sql) => new(source, Tenant, sql);

    /// <summary>A transaction with the tenant already set; commands made from it join it.</summary>
    public async Task<TenantTransaction> BeginAsync(CancellationToken cancellationToken = default)
    {
        var connection = await source.OpenConnectionAsync(cancellationToken);
        try
        {
            var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var set = new NpgsqlCommand(TenantDatabase.SetLocal(Tenant), connection, transaction))
            {
                await set.ExecuteNonQueryAsync(cancellationToken);
            }

            return new TenantTransaction(connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}

/// <summary>A tenant-scoped transaction and its connection; disposed uncommitted means rolled back.</summary>
public sealed class TenantTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
{
    public NpgsqlConnection Connection { get; } = connection;
    public NpgsqlTransaction Transaction { get; } = transaction;

    public NpgsqlCommand Command(string sql) => new(sql, Connection, Transaction);

    public Task CommitAsync(CancellationToken cancellationToken = default) => Transaction.CommitAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        await Transaction.DisposeAsync();
        await Connection.DisposeAsync();
    }
}

/// <summary>
/// A command that runs as one round trip of <c>SET LOCAL app.tenant_id</c> plus the
/// statement: both go before a single Sync, so Postgres runs them in one implicit
/// transaction and PgBouncer keeps one server connection for it. Named parameters ride a
/// prefixed command; positional ones (<c>$1</c>), which Npgsql will not split, a batch.
/// </summary>
public sealed class TenantCommand : IAsyncDisposable
{
    private readonly NpgsqlDataSource _source;
    private readonly TenantId _tenant;
    private readonly NpgsqlCommand _command;

    internal TenantCommand(NpgsqlDataSource source, TenantId tenant, string sql)
    {
        _source = source;
        _tenant = tenant;
        _command = new NpgsqlCommand(sql);
    }

    public NpgsqlParameterCollection Parameters => _command.Parameters;

    public async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = Prepare(connection);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _source.OpenConnectionAsync(cancellationToken);
        await using var command = Prepare(connection);
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>The reader owns the connection: disposing it closes it.</summary>
    public async Task<NpgsqlDataReader> ExecuteReaderAsync(CancellationToken cancellationToken = default)
    {
        var connection = await _source.OpenConnectionAsync(cancellationToken);
        try
        {
            var command = Prepare(connection);
            return await command.ExecuteReaderAsync(CommandBehavior.CloseConnection, cancellationToken);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private DbCommandLike Prepare(NpgsqlConnection connection)
    {
        if (Positional(_command.Parameters))
        {
            var batch = new NpgsqlBatch(connection);
            batch.BatchCommands.Add(new NpgsqlBatchCommand(TenantDatabase.SetLocal(_tenant)));
            var statement = new NpgsqlBatchCommand(_command.CommandText);
            foreach (NpgsqlParameter parameter in _command.Parameters) statement.Parameters.Add(parameter.Clone());
            batch.BatchCommands.Add(statement);
            return new DbCommandLike(batch);
        }

        _command.Connection = connection;
        _command.CommandText = $"{TenantDatabase.SetLocal(_tenant)};\n{_command.CommandText}";
        return new DbCommandLike(_command);
    }

    internal static bool Positional(NpgsqlParameterCollection parameters) =>
        parameters.Count > 0 && parameters.All(p => string.IsNullOrEmpty(p.ParameterName));

    public ValueTask DisposeAsync() => _command.DisposeAsync();

    /// <summary>The three executions, over a command or a batch.</summary>
    private readonly struct DbCommandLike : IAsyncDisposable
    {
        private readonly NpgsqlCommand? _command;
        private readonly NpgsqlBatch? _batch;

        public DbCommandLike(NpgsqlCommand command) { _command = command; _batch = null; }
        public DbCommandLike(NpgsqlBatch batch) { _command = null; _batch = batch; }

        public Task<int> ExecuteNonQueryAsync(CancellationToken ct) =>
            _command?.ExecuteNonQueryAsync(ct) ?? _batch!.ExecuteNonQueryAsync(ct);

        public Task<object?> ExecuteScalarAsync(CancellationToken ct) =>
            _command?.ExecuteScalarAsync(ct) ?? _batch!.ExecuteScalarAsync(ct);

        public Task<NpgsqlDataReader> ExecuteReaderAsync(CommandBehavior behavior, CancellationToken ct) =>
            _command?.ExecuteReaderAsync(behavior, ct) ?? _batch!.ExecuteReaderAsync(behavior, ct);

        // The command is the TenantCommand's own and outlives this; a batch is not.
        public ValueTask DisposeAsync() => _batch is null ? ValueTask.CompletedTask : _batch.DisposeAsync();
    }
}
