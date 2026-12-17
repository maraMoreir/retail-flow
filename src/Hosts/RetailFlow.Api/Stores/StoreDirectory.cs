using RetailFlow.SharedKernel.Identity;
using Npgsql;
using RetailFlow.Api.Devices;
using RetailFlow.DeviceManagement;
using RetailFlow.DeviceManagement.Fleet;

namespace RetailFlow.Api.Stores;

public sealed record StoreView(
    Guid Id, string Code, string Name, string Document, string StateCode, string TimeZone, string DayStart, bool Active, bool Pilot,
    int Devices, DateTimeOffset? LastSeen);

/// <summary>The network's stores, plus the store ids devices already use that nobody registered yet.</summary>
public sealed record StoreDirectoryView(IReadOnlyList<StoreView> Stores, IReadOnlyList<Guid> Unregistered);

/// <summary>
/// The store registry, <c>shared.stores</c> as schema-v1 designs it. A pilot store is one
/// whose Edges are in the pilot ring: they get a release after the internal devices and
/// before the rest of the network (ADR-0025). Marking or unmarking a store moves its
/// devices at once, and a device enrolled later in a pilot store starts in that ring.
/// </summary>
internal sealed class StoreDirectory(DeviceDataSource db)
{
    public const string Schema = """
        create schema if not exists shared;

        create table if not exists shared.stores (
            tenant_id   uuid        not null,
            id          uuid        not null,
            code        text        not null,
            name        text        not null,
            document    varchar(14) not null,
            state_code  char(2)     not null,
            time_zone   text        not null default 'America/Sao_Paulo',
            day_start   time        not null default '06:00',
            is_active   boolean     not null default true,
            pilot       boolean     not null default false,
            created_at  timestamptz not null default now(),
            updated_at  timestamptz not null default now(),
            primary key (tenant_id, id),
            constraint stores_code_uk unique (tenant_id, code),
            constraint stores_day_start_ck check (day_start < '12:00')
        );
        create index if not exists stores_document_ix on shared.stores (tenant_id, document);
        """;

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<StoreDirectoryView> ListAsync(Guid tenant, CancellationToken ct = default)
    {
        var stores = new List<StoreView>();
        await using (var command = db.For(TenantId.From(tenant)).CreateCommand("""
            select s.id, s.code, s.name, s.document, s.state_code, s.time_zone, s.day_start, s.is_active, s.pilot,
                   count(d.id) filter (where d.status = 'Active'), max(d.last_seen)
            from shared.stores s
            left join device_management.devices d on d.tenant_id = s.tenant_id and d.store_id = s.id
            where s.tenant_id = $1
            group by s.tenant_id, s.id
            order by s.code
            """))
        {
            command.Parameters.AddWithValue(tenant);
            await using var r = await command.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                stores.Add(new StoreView(
                    r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5),
                    r.GetFieldValue<TimeOnly>(6).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), r.GetBoolean(7), r.GetBoolean(8),
                    (int)r.GetInt64(9), r.IsDBNull(10) ? null : r.GetFieldValue<DateTimeOffset>(10)));
            }
        }

        var unregistered = new List<Guid>();
        await using (var command = db.For(TenantId.From(tenant)).CreateCommand("""
            select distinct d.store_id from device_management.devices d
            where d.tenant_id = $1 and not exists (select 1 from shared.stores s where s.tenant_id = d.tenant_id and s.id = d.store_id)
            order by 1
            """))
        {
            command.Parameters.AddWithValue(tenant);
            await using var r = await command.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) unregistered.Add(r.GetGuid(0));
        }

        return new StoreDirectoryView(stores, unregistered);
    }

    /// <summary>Creates or updates the store, and moves its devices into or out of the pilot ring, in one transaction. False when the code is another store's.</summary>
    public async Task<bool> SaveAsync(Guid tenant, StoreRecord store, CancellationToken ct = default)
    {
        await using var scoped = await db.For(TenantId.From(tenant)).BeginAsync(ct);
        var (connection, tx) = (scoped.Connection, scoped.Transaction);

        await using (var taken = new NpgsqlCommand("select 1 from shared.stores where tenant_id = $1 and code = $2 and id <> $3", connection, tx))
        {
            taken.Parameters.AddWithValue(tenant);
            taken.Parameters.AddWithValue(store.Code);
            taken.Parameters.AddWithValue(store.Id);
            if (await taken.ExecuteScalarAsync(ct) is not null) return false;
        }

        await using (var upsert = new NpgsqlCommand("""
            insert into shared.stores (tenant_id, id, code, name, document, state_code, time_zone, day_start, is_active, pilot)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10)
            on conflict (tenant_id, id) do update set
                code = excluded.code, name = excluded.name, document = excluded.document, state_code = excluded.state_code,
                time_zone = excluded.time_zone, day_start = excluded.day_start, is_active = excluded.is_active,
                pilot = excluded.pilot, updated_at = now()
            """, connection, tx))
        {
            upsert.Parameters.AddWithValue(tenant);
            upsert.Parameters.AddWithValue(store.Id);
            upsert.Parameters.AddWithValue(store.Code);
            upsert.Parameters.AddWithValue(store.Name);
            upsert.Parameters.AddWithValue(store.Document);
            upsert.Parameters.AddWithValue(store.StateCode);
            upsert.Parameters.AddWithValue(store.TimeZone);
            upsert.Parameters.AddWithValue(store.DayStart);
            upsert.Parameters.AddWithValue(store.Active);
            upsert.Parameters.AddWithValue(store.Pilot);
            await upsert.ExecuteNonQueryAsync(ct);
        }

        // Internal devices stay internal; everyone else follows the store.
        var devices = new List<(Guid Id, string Ring)>();
        await using (var read = new NpgsqlCommand(
            "select id, ring from device_management.devices where tenant_id = $1 and store_id = $2 and ring <> $3", connection, tx))
        {
            read.Parameters.AddWithValue(tenant);
            read.Parameters.AddWithValue(store.Id);
            read.Parameters.AddWithValue(nameof(Ring.Internal));
            await using var r = await read.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) devices.Add((r.GetGuid(0), r.GetString(1)));
        }

        foreach (var (id, ring) in devices)
        {
            var target = RolloutPolicy.RingFor(id, internalDevice: false, pilotStore: store.Pilot).ToString();
            if (target == ring) continue;
            await using var move = new NpgsqlCommand("update device_management.devices set ring = $2 where id = $1", connection, tx);
            move.Parameters.AddWithValue(id);
            move.Parameters.AddWithValue(target);
            await move.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return true;
    }
}
