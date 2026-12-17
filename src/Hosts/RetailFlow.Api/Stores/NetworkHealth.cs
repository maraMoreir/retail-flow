using RetailFlow.SharedKernel.Identity;
using RetailFlow.Api.Devices;

namespace RetailFlow.Api.Stores;

/// <summary>What one Store Edge said about itself on its last check-in (ADR-0013 business SLIs).</summary>
internal sealed record EdgeHealthReport(
    int Level,
    long OutboxPending,
    DateTimeOffset? OldestPendingAt,
    int SalesLastHour,
    double? SaleCloseP95Seconds,
    int ContingencyLastHour,
    DateTimeOffset? PriceAppliedAt);

internal sealed record DeviceHealthView(
    Guid DeviceId, string? Version, DateTimeOffset? LastSeen, DateTimeOffset? ReportedAt, EdgeHealthReport? Health);

internal sealed record StoreHealthView(Guid StoreId, string? Code, string? Name, bool Pilot, IReadOnlyList<DeviceHealthView> Devices);

/// <summary>
/// The network's health for the Admin: every active Edge with the last health it reported,
/// grouped by store. No judgement here - the thresholds are the screen's, next to the words
/// that explain them; this only says what each store last said and when.
/// </summary>
internal sealed class NetworkHealth(DeviceDataSource db)
{
    public const string Schema = """
        create table if not exists device_management.device_health (
            device_id              uuid primary key,
            reported_at            timestamptz not null,
            level                  int not null,
            outbox_pending         bigint not null,
            oldest_pending_at      timestamptz,
            sales_last_hour        int not null,
            sale_close_p95_seconds double precision,
            contingency_last_hour  int not null,
            price_applied_at       timestamptz
        );
        """;

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task ReportAsync(Guid device, EdgeHealthReport health, DateTimeOffset at, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(health);
        await using var command = db.Source.CreateCommand("""
            insert into device_management.device_health
                (device_id, reported_at, level, outbox_pending, oldest_pending_at, sales_last_hour, sale_close_p95_seconds, contingency_last_hour, price_applied_at)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            on conflict (device_id) do update set reported_at = $2, level = $3, outbox_pending = $4, oldest_pending_at = $5,
                sales_last_hour = $6, sale_close_p95_seconds = $7, contingency_last_hour = $8, price_applied_at = $9
            """);
        command.Parameters.AddWithValue(device);
        command.Parameters.AddWithValue(at);
        command.Parameters.AddWithValue(health.Level);
        command.Parameters.AddWithValue(health.OutboxPending);
        command.Parameters.AddWithValue((object?)health.OldestPendingAt?.ToUniversalTime() ?? DBNull.Value);
        command.Parameters.AddWithValue(health.SalesLastHour);
        command.Parameters.AddWithValue((object?)health.SaleCloseP95Seconds ?? DBNull.Value);
        command.Parameters.AddWithValue(health.ContingencyLastHour);
        command.Parameters.AddWithValue((object?)health.PriceAppliedAt?.ToUniversalTime() ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<StoreHealthView>> ListAsync(Guid tenant, CancellationToken ct = default)
    {
        // Read-only and refreshed by the screen: fine a moment behind, so it reads the replica.
        await using var command = db.ForRead(TenantId.From(tenant)).CreateCommand("""
            select d.store_id, s.code, s.name, coalesce(s.pilot, false), d.id, d.current_version, d.last_seen,
                   h.reported_at, h.level, h.outbox_pending, h.oldest_pending_at, h.sales_last_hour, h.sale_close_p95_seconds,
                   h.contingency_last_hour, h.price_applied_at
            from device_management.devices d
            left join shared.stores s on s.tenant_id = d.tenant_id and s.id = d.store_id
            left join device_management.device_health h on h.device_id = d.id
            where d.tenant_id = $1 and d.status = 'Active' and coalesce(s.is_active, true)
            order by s.code nulls last, d.store_id, d.enrolled_at
            """);
        command.Parameters.AddWithValue(tenant);
        var stores = new List<(Guid Id, string? Code, string? Name, bool Pilot, List<DeviceHealthView> Devices)>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var storeId = r.GetGuid(0);
            if (stores.Count == 0 || stores[^1].Id != storeId)
            {
                stores.Add((storeId, r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetBoolean(3), []));
            }

            EdgeHealthReport? health = r.IsDBNull(7) ? null : new EdgeHealthReport(
                r.GetInt32(8), r.GetInt64(9), Nullable(r, 10), r.GetInt32(11), r.IsDBNull(12) ? null : r.GetDouble(12), r.GetInt32(13), Nullable(r, 14));
            stores[^1].Devices.Add(new DeviceHealthView(
                r.GetGuid(4), r.IsDBNull(5) ? null : r.GetString(5), Nullable(r, 6), Nullable(r, 7), health));
        }

        return [.. stores.Select(s => new StoreHealthView(s.Id, s.Code, s.Name, s.Pilot, s.Devices))];
    }

    private static DateTimeOffset? Nullable(Npgsql.NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetFieldValue<DateTimeOffset>(i);
}
