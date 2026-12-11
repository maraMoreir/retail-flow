using RetailFlow.SharedKernel.Identity;
using System.Text.Json;
using Npgsql;
using RetailFlow.Contracts.Customers;

namespace RetailFlow.Customers.Persistence;

/// <summary>The schema's own connection pool - a singleton, so the store on it is too.</summary>
public sealed class CustomersDataSource(RetailFlow.Platform.Tenancy.TenantDatabase database)
{
    /// <summary>A tenant's transactions: <c>SET LOCAL app.tenant_id</c> first, so row-level security binds (ADR-0014).</summary>
    public RetailFlow.Platform.Tenancy.TenantSource For(TenantId tenant) => database.For(tenant);
}

/// <summary>Who is asking, from where - what every access to personal data is recorded with.</summary>
public sealed record Accessor(string Actor, Guid? StoreId);

/// <summary>
/// Every read and write of the customer replica, each access audited in the same
/// transaction as the read it records: an access that left no trail cannot happen, and
/// a trail of a read that failed is not written.
///
/// A singleton on its own data source, like the catalog replica, so the Wolverine handler
/// that feeds it depends on nothing scoped.
/// </summary>
public sealed class CustomerStore(CustomersDataSource db, DocumentFingerprint fingerprints, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Applies the ERP's changes. A customer whose CPF is not valid is skipped - it could
    /// never be looked up - and one who asked to be erased is not brought back: the erasure
    /// list is checked inside the same statement that writes.
    /// </summary>
    public async Task<int> ApplyAsync(CustomersChangedV1 change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var now = time.GetUtcNow();
        var written = 0;
        await using var scoped = await db.For(TenantId.From(change.TenantId)).BeginAsync(cancellationToken);
        var (connection, tx) = (scoped.Connection, scoped.Transaction);
        foreach (var c in change.Customers)
        {
            if (fingerprints.Of(c.Document) is not { } fingerprint) continue;
            written += await ExecAsync(connection, tx, """
                insert into customers.customers (tenant_id, customer_id, code, fingerprint, name, source, updated_at)
                select $1, $2, $3, $4, $5, $6, $7
                where not exists (select 1 from customers.erasures e where e.tenant_id = $1 and e.fingerprint = $4)
                on conflict (tenant_id, customer_id) do update set
                    code = excluded.code, fingerprint = excluded.fingerprint, name = excluded.name,
                    source = excluded.source, updated_at = excluded.updated_at
                where (customers.code, customers.fingerprint, customers.name) is distinct from (excluded.code, excluded.fingerprint, excluded.name)
                """, cancellationToken, change.TenantId, c.CustomerId, c.Code, fingerprint, c.Name, change.Source, now);
        }

        await tx.CommitAsync(cancellationToken);
        return written;
    }

    /// <summary>A till identifying a customer by CPF. Audited whether found or not - a miss is an access too.</summary>
    public async Task<CustomerCard?> LookupAsync(Guid tenant, string document, Accessor accessor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        if (fingerprints.Of(document) is not { } fingerprint) return null;

        await using var scoped = await db.For(TenantId.From(tenant)).BeginAsync(cancellationToken);
        var (connection, tx) = (scoped.Connection, scoped.Transaction);
        CustomerCard? card = null;
        await using (var command = new NpgsqlCommand("""
            select customer_id, code, name from customers.customers
            where tenant_id = $1 and fingerprint = $2 order by updated_at desc limit 1
            """, connection, tx))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = tenant });
            command.Parameters.Add(new NpgsqlParameter { Value = fingerprint });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)) card = new CustomerCard(reader.GetGuid(0), reader.GetString(1), reader.GetString(2));
        }

        await AuditAsync(connection, tx, tenant, fingerprint, card?.CustomerId, accessor, AccessPurpose.SaleIdentification, card is not null, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return card;
    }

    /// <summary>
    /// Erases the operational replica for one CPF and answers by category. Asked twice, it
    /// answers what it answered the first time - the erasure already happened.
    /// </summary>
    public async Task<ErasureAnswer?> EraseAsync(Guid tenant, string document, Accessor accessor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        if (fingerprints.Of(document) is not { } fingerprint) return null;

        await using var scoped = await db.For(TenantId.From(tenant)).BeginAsync(cancellationToken);
        var (connection, tx) = (scoped.Connection, scoped.Transaction);

        await using (var existing = new NpgsqlCommand("select answer::text from customers.erasures where tenant_id = $1 and fingerprint = $2", connection, tx))
        {
            existing.Parameters.Add(new NpgsqlParameter { Value = tenant });
            existing.Parameters.Add(new NpgsqlParameter { Value = fingerprint });
            if (await existing.ExecuteScalarAsync(cancellationToken) is string previous)
            {
                await AuditAsync(connection, tx, tenant, fingerprint, null, accessor, AccessPurpose.Erasure, true, cancellationToken);
                await tx.CommitAsync(cancellationToken);
                return JsonSerializer.Deserialize<ErasureAnswer>(previous, Json);
            }
        }

        var removed = await ExecAsync(connection, tx, "delete from customers.customers where tenant_id = $1 and fingerprint = $2",
            cancellationToken, tenant, fingerprint);
        var answer = ErasureAnswer.For(Guid.CreateVersion7(), removed > 0, time.GetUtcNow());
        await ExecAsync(connection, tx, """
            insert into customers.erasures (id, tenant_id, fingerprint, requested_by, at, answer)
            values ($1, $2, $3, $4, $5, $6::jsonb)
            """, cancellationToken, answer.ErasureId, tenant, fingerprint, accessor.Actor, answer.At, JsonSerializer.Serialize(answer, Json));
        await AuditAsync(connection, tx, tenant, fingerprint, null, accessor, AccessPurpose.Erasure, removed > 0, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return answer;
    }

    /// <summary>Who accessed this CPF's data, newest first - itself an access, and recorded as one.</summary>
    public async Task<IReadOnlyList<CustomerAccess>?> AccessesAsync(Guid tenant, string document, Accessor accessor, int max = 500, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        if (fingerprints.Of(document) is not { } fingerprint) return null;

        await using var scoped = await db.For(TenantId.From(tenant)).BeginAsync(cancellationToken);
        var (connection, tx) = (scoped.Connection, scoped.Transaction);
        var accesses = new List<CustomerAccess>();
        await using (var command = new NpgsqlCommand("""
            select id, customer_id, actor, store_id, purpose, found, at from customers.access_log
            where tenant_id = $1 and fingerprint = $2 order by at desc limit $3
            """, connection, tx))
        {
            command.Parameters.Add(new NpgsqlParameter { Value = tenant });
            command.Parameters.Add(new NpgsqlParameter { Value = fingerprint });
            command.Parameters.Add(new NpgsqlParameter { Value = max });
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                accesses.Add(new CustomerAccess(
                    reader.GetGuid(0), fingerprint, reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetGuid(3), PurposeOf(reader.GetString(4)), reader.GetBoolean(5),
                    reader.GetFieldValue<DateTimeOffset>(6)));
            }
        }

        await AuditAsync(connection, tx, tenant, fingerprint, null, accessor, AccessPurpose.AccessReview, accesses.Count > 0, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return accesses;
    }

    private Task<int> AuditAsync(NpgsqlConnection connection, NpgsqlTransaction tx, Guid tenant, string fingerprint, Guid? customerId,
        Accessor accessor, AccessPurpose purpose, bool found, CancellationToken cancellationToken) =>
        ExecAsync(connection, tx, """
            insert into customers.access_log (id, tenant_id, fingerprint, customer_id, actor, store_id, purpose, found, at)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            """, cancellationToken, Guid.CreateVersion7(), tenant, fingerprint, customerId, accessor.Actor, accessor.StoreId,
            NameOf(purpose), found, time.GetUtcNow());

    public static string NameOf(AccessPurpose purpose) => purpose switch
    {
        AccessPurpose.SaleIdentification => "sale_identification",
        AccessPurpose.Erasure => "erasure",
        AccessPurpose.AccessReview => "access_review",
        _ => throw new ArgumentOutOfRangeException(nameof(purpose)),
    };

    private static AccessPurpose PurposeOf(string name) => name switch
    {
        "sale_identification" => AccessPurpose.SaleIdentification,
        "erasure" => AccessPurpose.Erasure,
        _ => AccessPurpose.AccessReview,
    };

    private static async Task<int> ExecAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string sql, CancellationToken cancellationToken, params object?[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        foreach (var value in values) command.Parameters.Add(value is null ? new NpgsqlParameter { Value = DBNull.Value } : new NpgsqlParameter { Value = value });
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
