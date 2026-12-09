using RetailFlow.Platform.Tenancy;
using Npgsql;
using RetailFlow.ErpIntegration.Canonical;
using RetailFlow.ErpIntegration.Divergences;
using RetailFlow.ErpIntegration.Mapping;
using RetailFlow.ErpIntegration.Strategies;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.ErpConnector.Storage;

/// <summary>
/// The connector's own schema (C4 "PostgreSQL - schema erp"): watermarks per client and
/// entity, the De-Para, the divergence queue and the sales sent to each ERP. Nothing else
/// in the system reads it; the ERP's world stops here.
/// </summary>
public sealed class ErpStore(TenantDatabase database, TimeProvider time) : IWatermarkStore, IMappingStore, IDivergenceQueue
{
    public const string Schema = """
        create schema if not exists erp_integration;

        create table if not exists erp_integration.watermarks (
            tenant_id  uuid not null,
            entity     text not null,
            watermark  text not null,
            updated_at timestamptz not null,
            primary key (tenant_id, entity)
        );

        -- De-Para: the internal id is ours and never changes; the ERP code is the client's.
        create table if not exists erp_integration.mappings (
            tenant_id   uuid not null,
            entity      text not null,
            erp_code    text not null,
            internal_id uuid not null,
            created_at  timestamptz not null,
            primary key (tenant_id, entity, erp_code),
            unique (tenant_id, entity, internal_id)
        );

        create table if not exists erp_integration.divergences (
            id          uuid primary key,
            tenant_id   uuid not null,
            kind        text not null,
            reference   text not null,
            detail      text not null,
            owner       text not null,
            due_at      timestamptz not null,
            created_at  timestamptz not null,
            resolved_at timestamptz
        );
        alter table erp_integration.divergences add column if not exists resolution text;
        -- One open divergence per kind and reference: a daily job finding it again does not pile up.
        create unique index if not exists divergences_one_open_ix
            on erp_integration.divergences (tenant_id, kind, reference) where resolved_at is null;

        create table if not exists erp_integration.published_sales (
            tenant_id     uuid not null,
            sale_id       uuid not null,
            business_date date not null,
            adapter       text not null,
            erp_document  text,
            published_at  timestamptz not null,
            primary key (tenant_id, sale_id)
        );
        create index if not exists published_sales_day_ix on erp_integration.published_sales (tenant_id, business_date);
        """;

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var command = database.System.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // --- watermarks ------------------------------------------------------------------

    public async Task<string?> GetAsync(TenantId client, SyncEntity entity, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(client).CreateCommand("select watermark from erp_integration.watermarks where tenant_id = $1 and entity = $2");
        command.Parameters.AddWithValue(client.Value);
        command.Parameters.AddWithValue(entity.ToString());
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    public async Task SaveAsync(TenantId client, SyncEntity entity, string watermark, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(client).CreateCommand(
            "insert into erp_integration.watermarks (tenant_id, entity, watermark, updated_at) values ($1, $2, $3, $4) " +
            "on conflict (tenant_id, entity) do update set watermark = $3, updated_at = $4");
        command.Parameters.AddWithValue(client.Value);
        command.Parameters.AddWithValue(entity.ToString());
        command.Parameters.AddWithValue(watermark);
        command.Parameters.AddWithValue(time.GetUtcNow());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // --- De-Para ---------------------------------------------------------------------

    public async Task<Guid?> ResolveAsync(TenantId client, SyncEntity entity, string erpCode, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(client).CreateCommand("select internal_id from erp_integration.mappings where tenant_id = $1 and entity = $2 and erp_code = $3");
        command.Parameters.AddWithValue(client.Value);
        command.Parameters.AddWithValue(entity.ToString());
        command.Parameters.AddWithValue(erpCode);
        return await command.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    /// <summary>Race-safe: two syncs meeting a new code both end up with the same internal id.</summary>
    public async Task<Guid> GetOrCreateAsync(TenantId client, SyncEntity entity, string erpCode, CancellationToken cancellationToken = default)
    {
        await using (var insert = database.For(client).CreateCommand(
            "insert into erp_integration.mappings (tenant_id, entity, erp_code, internal_id, created_at) values ($1, $2, $3, $4, $5) on conflict do nothing"))
        {
            insert.Parameters.AddWithValue(client.Value);
            insert.Parameters.AddWithValue(entity.ToString());
            insert.Parameters.AddWithValue(erpCode);
            insert.Parameters.AddWithValue(Guid.CreateVersion7());
            insert.Parameters.AddWithValue(time.GetUtcNow());
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        return (await ResolveAsync(client, entity, erpCode, cancellationToken))!.Value;
    }

    // --- divergences -----------------------------------------------------------------

    public async Task EnqueueAsync(IReadOnlyList<Divergence> divergences, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(divergences);
        foreach (var d in divergences)
        {
            await using var command = database.For(d.Client).CreateCommand(
                "insert into erp_integration.divergences (id, tenant_id, kind, reference, detail, owner, due_at, created_at) " +
                "values ($1, $2, $3, $4, $5, $6, $7, $8) on conflict do nothing");
            command.Parameters.AddWithValue(d.Id);
            command.Parameters.AddWithValue(d.Client.Value);
            command.Parameters.AddWithValue(d.Kind.ToString());
            command.Parameters.AddWithValue(d.Reference);
            command.Parameters.AddWithValue(d.Detail);
            command.Parameters.AddWithValue(d.Owner);
            command.Parameters.AddWithValue(d.DueAt);
            command.Parameters.AddWithValue(time.GetUtcNow());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    public async Task<IReadOnlyList<Divergence>> OpenDivergencesAsync(TenantId client, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(client).CreateCommand(
            "select id, kind, reference, detail, owner, due_at from erp_integration.divergences where tenant_id = $1 and resolved_at is null order by due_at");
        command.Parameters.AddWithValue(client.Value);
        var list = new List<Divergence>();
        await using var r = await command.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken))
        {
            list.Add(new Divergence(r.GetGuid(0), client, Enum.Parse<DivergenceKind>(r.GetString(1)), r.GetString(2), r.GetString(3), r.GetString(4), r.GetFieldValue<DateTimeOffset>(5)));
        }

        return list;
    }

    /// <summary>Closes an open divergence, recording who closed it and how. False when there is none open with that id.</summary>
    public async Task<bool> ResolveDivergenceAsync(TenantId client, Guid id, string resolvedBy, string resolution, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(client).CreateCommand(
            "update erp_integration.divergences set resolved_at = $3, resolution = $4 " +
            "where tenant_id = $1 and id = $2 and resolved_at is null");
        command.Parameters.AddWithValue(client.Value);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(time.GetUtcNow());
        command.Parameters.AddWithValue($"{resolvedBy}: {resolution}");
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    // --- published sales -------------------------------------------------------------

    public async Task<bool> WasPublishedAsync(TenantId client, Guid saleId, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(client).CreateCommand("select 1 from erp_integration.published_sales where tenant_id = $1 and sale_id = $2");
        command.Parameters.AddWithValue(client.Value);
        command.Parameters.AddWithValue(saleId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    public async Task RecordPublishedAsync(TenantId client, Guid saleId, DateOnly businessDate, string adapter, string? erpDocument, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(client).CreateCommand(
            "insert into erp_integration.published_sales (tenant_id, sale_id, business_date, adapter, erp_document, published_at) " +
            "values ($1, $2, $3, $4, $5, $6) on conflict do nothing");
        command.Parameters.AddWithValue(client.Value);
        command.Parameters.AddWithValue(saleId);
        command.Parameters.AddWithValue(businessDate);
        command.Parameters.AddWithValue(adapter);
        command.Parameters.AddWithValue((object?)erpDocument ?? DBNull.Value);
        command.Parameters.AddWithValue(time.GetUtcNow());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // --- what the Admin reads ------------------------------------------------------

    public async Task<IReadOnlyList<(string Entity, string Watermark, DateTimeOffset UpdatedAt)>> WatermarksAsync(TenantId client, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(client).CreateCommand("select entity, watermark, updated_at from erp_integration.watermarks where tenant_id = $1 order by entity");
        command.Parameters.AddWithValue(client.Value);
        var rows = new List<(string, string, DateTimeOffset)>();
        await using var r = await command.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken)) rows.Add((r.GetString(0), r.GetString(1), r.GetFieldValue<DateTimeOffset>(2)));
        return rows;
    }

    public async Task<IReadOnlyDictionary<string, long>> MappingCountsAsync(TenantId client, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(client).CreateCommand("select entity, count(*) from erp_integration.mappings where tenant_id = $1 group by entity");
        command.Parameters.AddWithValue(client.Value);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        await using var r = await command.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken)) counts[r.GetString(0)] = r.GetInt64(1);
        return counts;
    }

    /// <summary>One page of the De-Para, searched by ERP code or internal id, newest first, and how many match in all.</summary>
    public async Task<(IReadOnlyList<(string Entity, string ErpCode, Guid InternalId, DateTimeOffset CreatedAt)> Items, long Total)> MappingsAsync(
        TenantId client, string? entity, string? search, int skip, int take, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(client).CreateCommand(
            "select entity, erp_code, internal_id, created_at, count(*) over () from erp_integration.mappings " +
            "where tenant_id = $1 and ($2::text is null or entity = $2) " +
            "and ($3::text is null or erp_code ilike '%' || $3 || '%' or internal_id::text like lower($3) || '%') " +
            "order by created_at desc, erp_code offset $4 limit $5");
        command.Parameters.AddWithValue(client.Value);
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)entity ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        command.Parameters.Add(new NpgsqlParameter { Value = (object?)search ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text });
        command.Parameters.AddWithValue(skip);
        command.Parameters.AddWithValue(take);
        var rows = new List<(string, string, Guid, DateTimeOffset)>();
        long total = 0;
        await using (var r = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await r.ReadAsync(cancellationToken))
            {
                rows.Add((r.GetString(0), r.GetString(1), r.GetGuid(2), r.GetFieldValue<DateTimeOffset>(3)));
                total = r.GetInt64(4);
            }
        }

        // A page past the end has no rows to carry the total: count it on its own.
        if (rows.Count == 0 && skip > 0)
        {
            var all = await MappingsAsync(client, entity, search, 0, 1, cancellationToken);
            total = all.Total;
        }

        return (rows, total);
    }

    public async Task<IReadOnlyList<Guid>> PublishedOnAsync(TenantId client, DateOnly businessDate, CancellationToken cancellationToken = default)
    {
        await using var command = database.For(client).CreateCommand("select sale_id from erp_integration.published_sales where tenant_id = $1 and business_date = $2");
        command.Parameters.AddWithValue(client.Value);
        command.Parameters.AddWithValue(businessDate);
        var ids = new List<Guid>();
        await using var r = await command.ExecuteReaderAsync(cancellationToken);
        while (await r.ReadAsync(cancellationToken)) ids.Add(r.GetGuid(0));
        return ids;
    }
}
