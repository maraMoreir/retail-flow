using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RetailFlow.Contracts.Catalog;

namespace RetailFlow.StoreCatalog.Persistence;

/// <summary>What changed since a store's watermark, in the shape the Store Edge's replica takes.</summary>
public sealed record CatalogFeed(long Watermark, IReadOnlyList<ReplicaProduct> Products, IReadOnlyList<ReplicaPriceRule> Rules);

/// <summary>
/// The catalog replica's write and read paths. Writes are upserts - the same event twice
/// leaves the same rows, which is what makes broker redelivery harmless here - and every
/// write stamps the next change sequence, so the edge feed never misses a row.
/// </summary>
public sealed class CatalogReplica(StoreCatalogDbContext db, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task ApplyAsync(CatalogChangedV1 change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var now = time.GetUtcNow();

        foreach (var p in change.Products)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into store_catalog.products (tenant_id, code, product_id, description, gtin, ncm, cest, unit, tax, source, active, updated_at, change_seq)
                values ({change.TenantId}, {p.Code}, {p.ProductId}, {p.Description}, {p.Gtin}, {p.Ncm}, {p.Cest}, {p.Unit},
                        {(p.Tax is null ? null : JsonSerializer.Serialize(p.Tax, Json))}::jsonb, {change.Source}, true, {now}, nextval('store_catalog.change_seq'))
                on conflict (tenant_id, code) do update set
                    product_id = excluded.product_id, description = excluded.description, gtin = excluded.gtin, ncm = excluded.ncm,
                    cest = excluded.cest, unit = excluded.unit, tax = excluded.tax, source = excluded.source, active = true,
                    updated_at = excluded.updated_at, change_seq = excluded.change_seq
                """, cancellationToken);
        }

        foreach (var r in change.Prices)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into store_catalog.price_rules (tenant_id, id, product_code, kind, price, valid_from, valid_to, source, active, change_seq)
                values ({change.TenantId}, {r.RuleId}, {r.Code}, 'list', {r.UnitPrice}, {r.ValidFrom.ToUniversalTime()}, {r.ValidTo?.ToUniversalTime()},
                        {change.Source}, true, nextval('store_catalog.change_seq'))
                on conflict (tenant_id, id) do update set
                    product_code = excluded.product_code, price = excluded.price, valid_from = excluded.valid_from,
                    valid_to = excluded.valid_to, active = true, change_seq = excluded.change_seq
                """, cancellationToken);
        }
    }

    /// <summary>A full snapshot finished: what that source did not touch since it started is gone from the ERP.</summary>
    public async Task CompleteSnapshotAsync(CatalogSnapshotCompletedV1 snapshot, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            update store_catalog.price_rules set active = false, change_seq = nextval('store_catalog.change_seq')
            where tenant_id = {snapshot.TenantId} and active and product_code in (
                select code from store_catalog.products
                where tenant_id = {snapshot.TenantId} and source = {snapshot.Source} and active and updated_at < {snapshot.StartedAt.ToUniversalTime()})
            """, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            update store_catalog.products set active = false, change_seq = nextval('store_catalog.change_seq')
            where tenant_id = {snapshot.TenantId} and source = {snapshot.Source} and active and updated_at < {snapshot.StartedAt.ToUniversalTime()}
            """, cancellationToken);
    }

    public async Task<CatalogFeed> SinceAsync(Guid tenant, long since, int max = 1000, CancellationToken cancellationToken = default)
    {
        var products = await db.Products.AsNoTracking()
            .Where(p => p.TenantId == tenant && p.ChangeSeq > since).OrderBy(p => p.ChangeSeq).Take(max).ToListAsync(cancellationToken);
        var rules = await db.PriceRules.AsNoTracking()
            .Where(r => r.TenantId == tenant && r.ChangeSeq > since).OrderBy(r => r.ChangeSeq).Take(max).ToListAsync(cancellationToken);

        // The watermark is the highest sequence fully delivered: if one list was cut at
        // max, the other must not run ahead of it.
        var cut = new[] { products.Count == max ? products[^1].ChangeSeq : long.MaxValue, rules.Count == max ? rules[^1].ChangeSeq : long.MaxValue }.Min();
        products = [.. products.Where(p => p.ChangeSeq <= cut)];
        rules = [.. rules.Where(r => r.ChangeSeq <= cut)];
        var watermark = products.Select(p => p.ChangeSeq).Concat(rules.Select(r => r.ChangeSeq)).DefaultIfEmpty(since).Max();
        return new CatalogFeed(watermark, products, rules);
    }
}
