using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace RetailFlow.Platform.Persistence;

/// <summary>
/// One database transaction across several module DbContexts.
///
/// Each module keeps its own context and schema (ADR-0001), but a sale must write the
/// sale, its payments, its stock movements, the cash session's figures, the idempotency
/// key and the outbox envelope atomically - ADR-0004 and ADR-0003 both depend on "same
/// transaction as the effect". So one context owns the connection and the transaction,
/// and the others join it before they touch the database. Same Postgres, same
/// connection: no distributed transaction, no two-phase commit.
///
/// Retrying belongs to the caller, around the whole unit: the client resends with the
/// same Idempotency-Key, which is what makes the retry safe.
/// </summary>
public sealed class SharedTransaction : IAsyncDisposable
{
    private readonly IDbContextTransaction _transaction;

    public DbContext Owner { get; }

    private SharedTransaction(DbContext owner, IDbContextTransaction transaction)
    {
        Owner = owner;
        _transaction = transaction;
    }

    public static async Task<SharedTransaction> BeginAsync(DbContext owner, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var transaction = await owner.Database.BeginTransactionAsync(cancellationToken);
        return new SharedTransaction(owner, transaction);
    }

    /// <summary>Puts <paramref name="context"/> on the owner's connection and transaction.</summary>
    public TContext Join<TContext>(TContext context)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(context);
        if (ReferenceEquals(context, Owner)) return context;

        context.Database.SetDbConnection(Owner.Database.GetDbConnection());
        context.Database.UseTransaction(_transaction.GetDbTransaction());
        return context;
    }

    /// <summary>Commit, for units that do not go through the Wolverine outbox.</summary>
    public Task CommitAsync(CancellationToken cancellationToken = default) => _transaction.CommitAsync(cancellationToken);

    /// <summary>Not committed by then means rolled back.</summary>
    public ValueTask DisposeAsync() => _transaction.DisposeAsync();
}
