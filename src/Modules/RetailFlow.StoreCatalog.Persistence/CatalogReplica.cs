using RetailFlow.SharedKernel.Identity;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using RetailFlow.Contracts.Catalog;

namespace RetailFlow.StoreCatalog.Persistence;

/// <summary>What changed since a store's watermark, in the shape the Store Edge's replica takes.</summary>
public sealed record CatalogFeed(long Watermark, IReadOnlyList<ReplicaProduct> Products, IReadOnlyList<ReplicaPriceRule> Rules);

/// <summary>The replica's own connection pool - a singleton, so its writer is too.</summary>
public sealed class StoreCatalogDataSource(RetailFlow.Platform.Tenancy.TenantDatabase database)
{
    /// <summary>A tenant's transactions: <c>SET LOCAL app.tenant_id</c> first, so row-level security binds (ADR-0014).</summary>
    public RetailFlow.Platform.Tenancy.TenantSource For(TenantId tenant) => database.For(tenant);

    /// <summary>The feed's reads: on the read replica when there is one (ADR-0010).</summary>
    public RetailFlow.Platform.Tenancy.TenantSource ForRead(TenantId tenant) => database.ForRead(tenant);
}

/// <summary>
/// The catalog replica's write path. Upserts that touch a row only when something in it
/// changed: the same event twice leaves the same rows *and the same sequence*, so a
/// redelivery does not make every store download what it already has. A real change
/// stamps the next change sequence, so the edge feed never misses one.
///
/// A singleton on its own data source rather than a DbContext: the handlers that call it
/// then depend on nothing scoped, and Wolverine's code generation, which failed to
/// compose a scoped DbContext with its EF middleware and silently dropped every message,
/// has nothing to compose. The read path stays on EF (<see cref="CatalogFeedReader"/>).
/// </summary>
public sealed class CatalogReplica(StoreCatalogDataSource db, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task ApplyAsync(CatalogChangedV1 change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var now = time.GetUtcNow();
        var readAt = change.ReadAt?.ToUniversalTime();
        await using var scoped = await db.For(TenantId.From(change.TenantId)).BeginAsync(cancellationToken);
        var (connection, tx) = (scoped.Connection, scoped.Transaction);

        // ADR-0015: the batch goes in by binary COPY to a staging table that lives only as long
        // as this transaction (no WAL, nothing left behind if it dies), and one statement per
        // table merges it - instead of a round trip per row. A code twice in one batch keeps
        // the last, as the row-by-row upsert did; ON CONFLICT cannot touch a row twice.
        var products = change.Products.GroupBy(p => p.Code, StringComparer.Ordinal).Select(g => g.Last()).ToList();
        if (products.Count > 0)
        {
            await ExecAsync(connection, tx, """
                create temp table products_import (
                    code text not null, product_id uuid not null, description text not null, gtin text, ncm text, cest text,
                    unit text not null, tax jsonb) on commit drop
                """, cancellationToken);
            await using (var copy = await connection.BeginBinaryImportAsync(
                "copy products_import (code, product_id, description, gtin, ncm, cest, unit, tax) from stdin (format binary)", cancellationToken))
            {
                foreach (var p in products)
                {
                    await copy.StartRowAsync(cancellationToken);
                    await copy.WriteAsync(p.Code, NpgsqlDbType.Text, cancellationToken);
                    await copy.WriteAsync(p.ProductId, NpgsqlDbType.Uuid, cancellationToken);
                    await copy.WriteAsync(p.Description, NpgsqlDbType.Text, cancellationToken);
                    await WriteNullableAsync(copy, p.Gtin, cancellationToken);
                    await WriteNullableAsync(copy, p.Ncm, cancellationToken);
                    await WriteNullableAsync(copy, p.Cest, cancellationToken);
                    await copy.WriteAsync(p.Unit, NpgsqlDbType.Text, cancellationToken);
                    if (p.Tax is null) await copy.WriteNullAsync(cancellationToken);
                    else await copy.WriteAsync(JsonSerializer.Serialize(p.Tax, Json), NpgsqlDbType.Jsonb, cancellationToken);
                }

                await copy.CompleteAsync(cancellationToken);
            }

            await ExecAsync(connection, tx, """
                insert into store_catalog.products (tenant_id, code, product_id, description, gtin, ncm, cest, unit, tax, source, active, updated_at, change_seq, source_at)
                select $1, i.code, i.product_id, i.description, i.gtin, i.ncm, i.cest, i.unit, i.tax, $2, true, $3, nextval('store_catalog.change_seq'), $4
                from products_import i
                on conflict (tenant_id, code) do update set
                    product_id = excluded.product_id, description = excluded.description, gtin = excluded.gtin, ncm = excluded.ncm,
                    cest = excluded.cest, unit = excluded.unit, tax = excluded.tax, source = excluded.source, active = true,
                    updated_at = excluded.updated_at, change_seq = excluded.change_seq, source_at = coalesce(excluded.source_at, products.source_at)
                where (products.source_at is null or excluded.source_at is null or excluded.source_at >= products.source_at)
                  and (products.product_id, products.description, products.gtin, products.ncm, products.cest, products.unit, products.tax, products.active)
                      is distinct from (excluded.product_id, excluded.description, excluded.gtin, excluded.ncm, excluded.cest, excluded.unit, excluded.tax, true)
                """, cancellationToken, change.TenantId, change.Source, now, readAt);
        }

        var prices = change.Prices.GroupBy(r => r.RuleId, StringComparer.Ordinal).Select(g => g.Last()).ToList();
        if (prices.Count > 0)
        {
            await ExecAsync(connection, tx, """
                create temp table price_rules_import (
                    id text not null, product_code text not null, price numeric not null, valid_from timestamptz not null, valid_to timestamptz) on commit drop
                """, cancellationToken);
            await using (var copy = await connection.BeginBinaryImportAsync(
                "copy price_rules_import (id, product_code, price, valid_from, valid_to) from stdin (format binary)", cancellationToken))
            {
                foreach (var r in prices)
                {
                    await copy.StartRowAsync(cancellationToken);
                    await copy.WriteAsync(r.RuleId, NpgsqlDbType.Text, cancellationToken);
                    await copy.WriteAsync(r.Code, NpgsqlDbType.Text, cancellationToken);
                    await copy.WriteAsync(r.UnitPrice, NpgsqlDbType.Numeric, cancellationToken);
                    await copy.WriteAsync(r.ValidFrom.ToUniversalTime(), NpgsqlDbType.TimestampTz, cancellationToken);
                    if (r.ValidTo is { } to) await copy.WriteAsync(to.ToUniversalTime(), NpgsqlDbType.TimestampTz, cancellationToken);
                    else await copy.WriteNullAsync(cancellationToken);
                }

                await copy.CompleteAsync(cancellationToken);
            }

            await ExecAsync(connection, tx, """
                insert into store_catalog.price_rules (tenant_id, id, product_code, kind, price, valid_from, valid_to, source, active, change_seq, source_at)
                select $1, i.id, i.product_code, 'list', i.price, i.valid_from, i.valid_to, $2, true, nextval('store_catalog.change_seq'), $3
                from price_rules_import i
                on conflict (tenant_id, id) do update set
                    product_code = excluded.product_code, price = excluded.price, valid_from = excluded.valid_from,
                    valid_to = excluded.valid_to, active = true, change_seq = excluded.change_seq, source_at = coalesce(excluded.source_at, price_rules.source_at)
                where (price_rules.source_at is null or excluded.source_at is null or excluded.source_at >= price_rules.source_at)
                  and (price_rules.product_code, price_rules.price, price_rules.valid_from, price_rules.valid_to, price_rules.active)
                      is distinct from (excluded.product_code, excluded.price, excluded.valid_from, excluded.valid_to, true)
                """, cancellationToken, change.TenantId, change.Source, readAt);
        }

        await tx.CommitAsync(cancellationToken);
    }

    private static async Task WriteNullableAsync(NpgsqlBinaryImporter copy, string? value, CancellationToken cancellationToken)
    {
        if (value is null) await copy.WriteNullAsync(cancellationToken);
        else await copy.WriteAsync(value, NpgsqlDbType.Text, cancellationToken);
    }

    /// <summary>A full snapshot finished: what that source did not touch since it started is gone from the ERP.</summary>
    public async Task CompleteSnapshotAsync(CatalogSnapshotCompletedV1 snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await using var scoped = await db.For(TenantId.From(snapshot.TenantId)).BeginAsync(cancellationToken);
        var (connection, tx) = (scoped.Connection, scoped.Transaction);
        await ExecAsync(connection, tx, """
            update store_catalog.price_rules set active = false, change_seq = nextval('store_catalog.change_seq')
            where tenant_id = $1 and active and product_code in (
                select code from store_catalog.products
                where tenant_id = $1 and source = $2 and active and updated_at < $3)
            """, cancellationToken, snapshot.TenantId, snapshot.Source, snapshot.StartedAt.ToUniversalTime());
        await ExecAsync(connection, tx, """
            update store_catalog.products set active = false, change_seq = nextval('store_catalog.change_seq')
            where tenant_id = $1 and source = $2 and active and updated_at < $3
            """, cancellationToken, snapshot.TenantId, snapshot.Source, snapshot.StartedAt.ToUniversalTime());
        await tx.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// A price snapshot finished: every active rule from that source it did not list is gone
    /// from the ERP. Each one removed takes a new change sequence, so the stores receive it in
    /// removedPriceRules and stop charging it. A rule listed but not yet arrived is not a row
    /// yet, so nothing depends on which event lands first.
    /// </summary>
    public async Task CompletePriceSnapshotAsync(PriceSnapshotCompletedV1 snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await using var scoped = await db.For(TenantId.From(snapshot.TenantId)).BeginAsync(cancellationToken);
        var (connection, tx) = (scoped.Connection, scoped.Transaction);
        await using var command = new NpgsqlCommand("""
            update store_catalog.price_rules set active = false, change_seq = nextval('store_catalog.change_seq')
            where tenant_id = $1 and source = $2 and active and not (id = any($3))
            """, connection, tx);
        command.Parameters.Add(new NpgsqlParameter { Value = snapshot.TenantId });
        command.Parameters.Add(new NpgsqlParameter { Value = snapshot.Source });
        command.Parameters.Add(new NpgsqlParameter { Value = snapshot.RuleIds.ToArray() });
        await command.ExecuteNonQueryAsync(cancellationToken);
        await scoped.CommitAsync(cancellationToken);
    }

    private static async Task ExecAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string sql, CancellationToken cancellationToken, params object?[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, tx);
        foreach (var value in values) command.Parameters.Add(value is null ? new NpgsqlParameter { Value = DBNull.Value } : new NpgsqlParameter { Value = value });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>
/// The edge feed's read path - every store polls it, so it is the read that goes to the read
/// replica when there is one (ADR-0010). A replica a moment behind only means a store gets a
/// change on its next poll: the watermark comes from the same reads, so nothing is skipped.
/// </summary>
public sealed class CatalogFeedReader(StoreCatalogDataSource db)
{
    public async Task<CatalogFeed> SinceAsync(Guid tenant, long since, int max = 1000, CancellationToken cancellationToken = default)
    {
        var source = db.ForRead(TenantId.From(tenant));
        var products = new List<ReplicaProduct>();
        await using (var command = source.CreateCommand("""
            select code, product_id, description, gtin, ncm, cest, unit, tax::text, source, active, updated_at, change_seq, source_at
            from store_catalog.products where tenant_id = $1 and change_seq > $2 order by change_seq limit $3
            """))
        {
            command.Parameters.AddWithValue(tenant);
            command.Parameters.AddWithValue(since);
            command.Parameters.AddWithValue(max);
            await using var r = await command.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                products.Add(new ReplicaProduct
                {
                    TenantId = tenant, Code = r.GetString(0), ProductId = r.GetGuid(1), Description = r.GetString(2),
                    Gtin = r.IsDBNull(3) ? null : r.GetString(3), Ncm = r.IsDBNull(4) ? null : r.GetString(4), Cest = r.IsDBNull(5) ? null : r.GetString(5),
                    Unit = r.GetString(6), Tax = r.IsDBNull(7) ? null : r.GetString(7), Source = r.GetString(8), Active = r.GetBoolean(9),
                    UpdatedAt = r.GetFieldValue<DateTimeOffset>(10), ChangeSeq = r.GetInt64(11),
                    SourceAt = r.IsDBNull(12) ? null : r.GetFieldValue<DateTimeOffset>(12),
                });
            }
        }

        var rules = new List<ReplicaPriceRule>();
        await using (var command = source.CreateCommand("""
            select id, product_code, kind, price, valid_from, valid_to, source, active, change_seq, source_at
            from store_catalog.price_rules where tenant_id = $1 and change_seq > $2 order by change_seq limit $3
            """))
        {
            command.Parameters.AddWithValue(tenant);
            command.Parameters.AddWithValue(since);
            command.Parameters.AddWithValue(max);
            await using var r = await command.ExecuteReaderAsync(cancellationToken);
            while (await r.ReadAsync(cancellationToken))
            {
                rules.Add(new ReplicaPriceRule
                {
                    TenantId = tenant, Id = r.GetString(0), ProductCode = r.GetString(1), Kind = r.GetString(2), Price = r.GetDecimal(3),
                    ValidFrom = r.GetFieldValue<DateTimeOffset>(4), ValidTo = r.IsDBNull(5) ? null : r.GetFieldValue<DateTimeOffset>(5),
                    Source = r.GetString(6), Active = r.GetBoolean(7), ChangeSeq = r.GetInt64(8),
                    SourceAt = r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9),
                });
            }
        }

        // The watermark is the highest sequence fully delivered: if one list was cut at
        // max, the other must not run ahead of it.
        var cut = new[] { products.Count == max ? products[^1].ChangeSeq : long.MaxValue, rules.Count == max ? rules[^1].ChangeSeq : long.MaxValue }.Min();
        products = [.. products.Where(p => p.ChangeSeq <= cut)];
        rules = [.. rules.Where(r => r.ChangeSeq <= cut)];
        var watermark = products.Select(p => p.ChangeSeq).Concat(rules.Select(r => r.ChangeSeq)).DefaultIfEmpty(since).Max();
        return new CatalogFeed(watermark, products, rules);
    }
}
