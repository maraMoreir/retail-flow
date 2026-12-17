using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Platform.Tenancy;

/// <summary>The tenant of the current unit of work (a request), set once the caller is authenticated.</summary>
public sealed class TenantScope
{
    public TenantId? Current { get; set; }
}

/// <summary>
/// Scopes EF Core's transactions to the tenant (ADR-0014): <c>SET LOCAL app.tenant_id</c>
/// as the first statement of every transaction a context begins. Contexts that join it
/// (<see cref="Persistence.SharedTransaction"/>) share the transaction, and so the setting.
/// No tenant, no setting: RLS then shows nothing and refuses every write.
/// </summary>
public sealed class TenantTransactionInterceptor(TenantScope scope) : DbTransactionInterceptor
{
    public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    {
        if (scope.Current is { } tenant)
        {
            using var set = new NpgsqlCommand(TenantDatabase.SetLocal(tenant), (NpgsqlConnection)connection, (NpgsqlTransaction)result);
            set.ExecuteNonQuery();
        }

        return result;
    }

    public override async ValueTask<DbTransaction> TransactionStartedAsync(
        DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken cancellationToken = default)
    {
        if (scope.Current is { } tenant)
        {
            await using var set = new NpgsqlCommand(TenantDatabase.SetLocal(tenant), (NpgsqlConnection)connection, (NpgsqlTransaction)result);
            await set.ExecuteNonQueryAsync(cancellationToken);
        }

        return result;
    }
}

/// <summary>
/// The statements EF runs outside a transaction - queries, mostly - travel as a batch of
/// <c>SET LOCAL app.tenant_id</c> plus the statement: one Sync, one implicit transaction,
/// one PgBouncer server connection. (A prefix in the SQL text would not do: EF uses
/// positional parameters, and Npgsql does not split a positional command.)
/// </summary>
public sealed class TenantCommandInterceptor(TenantScope scope) : DbCommandInterceptor
{
    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) =>
        Batch(command) is { } batch ? InterceptionResult<DbDataReader>.SuppressWithResult(await batch.ExecuteReaderAsync(cancellationToken)) : result;

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        Batch(command) is { } batch ? InterceptionResult<int>.SuppressWithResult(await batch.ExecuteNonQueryAsync(cancellationToken)) : result;

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) =>
        Batch(command) is { } batch ? InterceptionResult<object>.SuppressWithResult((await batch.ExecuteScalarAsync(cancellationToken))!) : result;

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) =>
        Batch(command) is { } batch ? InterceptionResult<DbDataReader>.SuppressWithResult(batch.ExecuteReader()) : result;

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) =>
        Batch(command) is { } batch ? InterceptionResult<int>.SuppressWithResult(batch.ExecuteNonQuery()) : result;

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result) =>
        Batch(command) is { } batch ? InterceptionResult<object>.SuppressWithResult(batch.ExecuteScalar()!) : result;

    private NpgsqlBatch? Batch(DbCommand command)
    {
        if (command.Transaction is not null || scope.Current is not { } tenant) return null; // in a transaction: already set

        var npgsql = (NpgsqlCommand)command;
        var batch = new NpgsqlBatch(npgsql.Connection!);
        batch.BatchCommands.Add(new NpgsqlBatchCommand(TenantDatabase.SetLocal(tenant)));
        var statement = new NpgsqlBatchCommand(npgsql.CommandText);
        foreach (NpgsqlParameter parameter in npgsql.Parameters) statement.Parameters.Add(parameter.Clone());
        batch.BatchCommands.Add(statement);
        return batch;
    }
}

/// <summary>
/// EF Core skips the transaction when SaveChanges has a single statement. The row count EF
/// then reads would be the <c>SET LOCAL</c>'s, not the write's - so SaveChanges always opens
/// one, and <see cref="TenantTransactionInterceptor"/> scopes it.
/// </summary>
public sealed class TenantSaveChangesInterceptor : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Always(eventData);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Always(eventData);
        return ValueTask.FromResult(result);
    }

    private static void Always(DbContextEventData eventData)
    {
        if (eventData.Context is { } context) context.Database.AutoTransactionBehavior = Microsoft.EntityFrameworkCore.AutoTransactionBehavior.Always;
    }
}
