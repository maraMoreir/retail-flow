using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using RetailFlow.Coordination.Idempotency;
using RetailFlow.Platform.Persistence;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Platform.Idempotency;

/// <summary>
/// <see cref="IIdempotencyStore"/> on <c>shared.idempotency_keys</c>, inside the caller's
/// transaction (ADR-0004): the <see cref="SharedDbContext"/> must have joined the
/// <see cref="SharedTransaction"/> of the effect it guards.
///
/// Concurrency comes from Postgres, not from code: two requests with the same key both
/// INSERT; the second blocks on the first's uncommitted row, and once the first commits
/// it sees the conflict and reads the completed response. A rolled-back first attempt
/// leaves nothing behind, so the second simply proceeds.
/// </summary>
public sealed class PostgresIdempotencyStore(SharedDbContext db, TimeProvider time) : IIdempotencyStore
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(7);

    public async Task<IdempotencyBegin> TryBeginAsync(
        TenantId tenant, IdempotencyKey key, string endpoint, ReadOnlyMemory<byte> payloadHash, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        await using (var insert = Command(
            "INSERT INTO shared.idempotency_keys (tenant_id, key, endpoint, request_hash, status, created_at, expires_at) " +
            "VALUES (@tenant, @key, @endpoint, @hash, 'in_flight', @now, @expires) " +
            "ON CONFLICT (tenant_id, key) DO NOTHING"))
        {
            insert.Parameters.AddWithValue("tenant", tenant.Value);
            insert.Parameters.AddWithValue("key", key.Value);
            insert.Parameters.AddWithValue("endpoint", endpoint);
            insert.Parameters.AddWithValue("hash", payloadHash.ToArray());
            insert.Parameters.AddWithValue("now", now);
            insert.Parameters.AddWithValue("expires", now + Retention);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) == 1) return IdempotencyBegin.Proceed;
        }

        await using var select = Command(
            "SELECT endpoint, request_hash, status, response_code, response_body " +
            "FROM shared.idempotency_keys WHERE tenant_id = @tenant AND key = @key");
        select.Parameters.AddWithValue("tenant", tenant.Value);
        select.Parameters.AddWithValue("key", key.Value);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return IdempotencyBegin.Proceed;

        var sameRequest = reader.GetString(0) == endpoint && ((byte[])reader[1]).AsSpan().SequenceEqual(payloadHash.Span);
        if (!sameRequest) return new IdempotencyBegin(IdempotencyOutcome.PayloadMismatch, null, null);
        if (reader.GetString(2) != "completed") return new IdempotencyBegin(IdempotencyOutcome.InFlight, null, null);

        return new IdempotencyBegin(
            IdempotencyOutcome.AlreadyCompleted,
            reader.IsDBNull(3) ? null : reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4));
    }

    public async Task CompleteAsync(
        TenantId tenant, IdempotencyKey key, int statusCode, string responseJson, CancellationToken cancellationToken = default)
    {
        await using var update = Command(
            "UPDATE shared.idempotency_keys SET status = 'completed', response_code = @code, response_body = @body " +
            "WHERE tenant_id = @tenant AND key = @key");
        update.Parameters.AddWithValue("tenant", tenant.Value);
        update.Parameters.AddWithValue("key", key.Value);
        update.Parameters.AddWithValue("code", statusCode);
        update.Parameters.AddWithValue("body", responseJson);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    private NpgsqlCommand Command(string sql)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction
            ?? throw new InvalidOperationException("The idempotency key must be written in the transaction of the effect it guards.");
        return new NpgsqlCommand(sql, connection, transaction);
    }
}
