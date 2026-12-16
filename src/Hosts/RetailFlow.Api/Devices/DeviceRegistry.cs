using System.Security.Cryptography;
using System.Text;
using Npgsql;
using RetailFlow.DeviceManagement;
using RetailFlow.DeviceManagement.Fleet;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Api.Devices;

/// <summary>The device registry's own connection pool.</summary>
internal sealed class DeviceDataSource(RetailFlow.Platform.Tenancy.TenantDatabase database)
{
    /// <summary>
    /// The owner connection, for the device's own lifecycle - enrollment, proof nonces,
    /// heartbeats, certificates, rollouts. Those calls are keyed by a device that proved
    /// itself with its key, and enrollment is how the tenant is found in the first place.
    /// </summary>
    public NpgsqlDataSource Source => database.System;

    /// <summary>A tenant's view, row-level security bound (ADR-0014): the back office's reads and writes.</summary>
    public RetailFlow.Platform.Tenancy.TenantSource For(TenantId tenant) => database.For(tenant);

    /// <summary>Back-office reads that may be a moment behind: on the read replica when there is one (ADR-0010).</summary>
    public RetailFlow.Platform.Tenancy.TenantSource ForRead(TenantId tenant) => database.ForRead(tenant);
}

internal sealed record DeviceView(
    Guid Id, Guid Store, string Status, string Ring, string? Version, string UpdateStatus, DateTimeOffset? LastSeen,
    string? CertificateThumbprint, DateTimeOffset? CertificateNotAfter, string? CertificateStage, bool Silent, IReadOnlyList<string> Alerts);

/// <summary>
/// The fleet inventory (ADR-0025, ADR-0026, ADR-0019): devices, single-use enrollment
/// tokens (stored as hashes - the token is a credential), proof nonces, the A1 inventory,
/// alerts and rollouts. Single use is the database's job: redeeming a token or a nonce is
/// one statement that succeeds once.
/// </summary>
internal sealed class DeviceRegistry(DeviceDataSource db, TimeProvider time)
{
    public const string Schema = """
        create schema if not exists device_management;

        create table if not exists device_management.enrollment_tokens (
            token_hash  bytea primary key,
            tenant_id   uuid not null,
            store_id    uuid not null,
            expires_at  timestamptz not null,
            redeemed_at timestamptz
        );

        create table if not exists device_management.devices (
            id               uuid primary key,
            tenant_id        uuid not null,
            store_id         uuid not null,
            public_key       text not null,
            status           text not null check (status in ('Active', 'Revoked')),
            enrolled_at      timestamptz not null,
            revoked_at       timestamptz,
            ring             text not null,
            current_version  text,
            contract_version int,
            update_status    text not null,
            last_seen        timestamptz,
            last_origin      text,
            constraint devices_revoked_ck check ((status = 'Revoked') = (revoked_at is not null))
        );

        create table if not exists device_management.used_nonces (
            device_id uuid not null,
            nonce     text not null,
            used_at   timestamptz not null,
            primary key (device_id, nonce)
        );

        create table if not exists device_management.certificates (
            device_id   uuid primary key,
            thumbprint  text not null,
            not_after   timestamptz not null,
            reported_at timestamptz not null
        );

        create table if not exists device_management.alerts (
            id        bigserial primary key,
            device_id uuid not null,
            kind      text not null,
            detail    text not null,
            at        timestamptz not null
        );

        create table if not exists device_management.rollouts (
            version     text primary key,
            package_url text not null,
            sha256      text not null,
            signature   text not null,
            ring        text not null,
            ring_since  timestamptz not null,
            created_at  timestamptz not null
        );
        """;

    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    // --- enrollment ------------------------------------------------------------------

    public async Task SaveTokenAsync(TenantId tenant, DeviceManagement.Enrollment.EnrollmentToken token, CancellationToken ct = default)
    {
        await using var command = db.For(tenant).CreateCommand(
            "insert into device_management.enrollment_tokens (token_hash, tenant_id, store_id, expires_at) values ($1, $2, $3, $4)");
        command.Parameters.AddWithValue(Hash(token.Value));
        command.Parameters.AddWithValue(tenant.Value);
        command.Parameters.AddWithValue(token.Store.Value);
        command.Parameters.AddWithValue(token.ExpiresAt);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Burns the token and registers the device in one transaction; null if the token is unknown, used or expired.</summary>
    public async Task<(Guid Device, Guid Store, Guid Tenant)?> EnrollAsync(string token, string publicKey, bool pilot, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        await using var connection = await db.Source.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        Guid store, tenant;
        await using (var burn = new NpgsqlCommand(
            "update device_management.enrollment_tokens set redeemed_at = $2 where token_hash = $1 and redeemed_at is null and expires_at > $2 " +
            "returning store_id, tenant_id", connection, tx))
        {
            burn.Parameters.AddWithValue(Hash(token));
            burn.Parameters.AddWithValue(now);
            await using var reader = await burn.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            (store, tenant) = (reader.GetGuid(0), reader.GetGuid(1));
        }

        // A store registered as pilot puts its new Edges in the pilot ring, whatever the Edge says.
        await using (var registered = new NpgsqlCommand("select pilot from shared.stores where tenant_id = $1 and id = $2", connection, tx))
        {
            registered.Parameters.AddWithValue(tenant);
            registered.Parameters.AddWithValue(store);
            if (await registered.ExecuteScalarAsync(ct) is true) pilot = true;
        }

        var id = Guid.CreateVersion7();
        await using (var insert = new NpgsqlCommand(
            "insert into device_management.devices (id, tenant_id, store_id, public_key, status, enrolled_at, ring, update_status) " +
            "values ($1, $2, $3, $4, 'Active', $5, $6, 'Idle')", connection, tx))
        {
            insert.Parameters.AddWithValue(id);
            insert.Parameters.AddWithValue(tenant);
            insert.Parameters.AddWithValue(store);
            insert.Parameters.AddWithValue(publicKey);
            insert.Parameters.AddWithValue(now);
            insert.Parameters.AddWithValue(RolloutPolicy.RingFor(id, internalDevice: false, pilotStore: pilot).ToString());
            await insert.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return (id, store, tenant);
    }

    /// <summary>A proof's nonce counts once: the second use of the same nonce is a replay.</summary>
    public async Task<bool> UseNonceAsync(Guid device, string nonce, CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand(
            "insert into device_management.used_nonces (device_id, nonce, used_at) values ($1, $2, $3) on conflict do nothing");
        command.Parameters.AddWithValue(device);
        command.Parameters.AddWithValue(nonce);
        command.Parameters.AddWithValue(time.GetUtcNow());
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    // --- devices ---------------------------------------------------------------------

    public async Task<(Device Device, Guid Tenant)?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand(
            "select store_id, public_key, status, enrolled_at, revoked_at, ring, current_version, contract_version, update_status, last_seen, last_origin, tenant_id " +
            "from device_management.devices where id = $1");
        command.Parameters.AddWithValue(id);
        await using var r = await command.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return (Device.Restore(DeviceId.From(id), StoreId.From(r.GetGuid(0)), r.GetString(1), Enum.Parse<DeviceStatus>(r.GetString(2)),
            r.GetFieldValue<DateTimeOffset>(3), r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4), Enum.Parse<Ring>(r.GetString(5)),
            r.IsDBNull(6) ? null : r.GetString(6), r.IsDBNull(7) ? null : r.GetInt32(7), Enum.Parse<UpdateStatus>(r.GetString(8)),
            r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9), r.IsDBNull(10) ? null : r.GetString(10)), r.GetGuid(11));
    }

    public async Task SaveAsync(Device device, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        await using var command = db.Source.CreateCommand(
            "update device_management.devices set status = $2, revoked_at = $3, ring = $4, current_version = $5, contract_version = $6, " +
            "update_status = $7, last_seen = $8, last_origin = $9 where id = $1");
        command.Parameters.AddWithValue(device.Id.Value);
        command.Parameters.AddWithValue(device.Status.ToString());
        command.Parameters.AddWithValue((object?)device.RevokedAt ?? DBNull.Value);
        command.Parameters.AddWithValue(device.Ring.ToString());
        command.Parameters.AddWithValue((object?)device.CurrentVersion ?? DBNull.Value);
        command.Parameters.AddWithValue((object?)device.ContractVersion ?? DBNull.Value);
        command.Parameters.AddWithValue(device.UpdateStatus.ToString());
        command.Parameters.AddWithValue((object?)device.LastSeen ?? DBNull.Value);
        command.Parameters.AddWithValue((object?)device.LastOrigin ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task AlertAsync(Guid device, string kind, string detail, CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand("insert into device_management.alerts (device_id, kind, detail, at) values ($1, $2, $3, $4)");
        command.Parameters.AddWithValue(device);
        command.Parameters.AddWithValue(kind);
        command.Parameters.AddWithValue(detail);
        command.Parameters.AddWithValue(time.GetUtcNow());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task ReportCertificateAsync(Guid device, string thumbprint, DateTimeOffset notAfter, CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand(
            "insert into device_management.certificates (device_id, thumbprint, not_after, reported_at) values ($1, $2, $3, $4) " +
            "on conflict (device_id) do update set thumbprint = $2, not_after = $3, reported_at = $4");
        command.Parameters.AddWithValue(device);
        command.Parameters.AddWithValue(thumbprint);
        command.Parameters.AddWithValue(notAfter.ToUniversalTime());
        command.Parameters.AddWithValue(time.GetUtcNow());
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<IReadOnlyList<DeviceView>> InventoryAsync(Guid tenant, CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        await using var command = db.For(TenantId.From(tenant)).CreateCommand("""
            select d.id, d.store_id, d.status, d.ring, d.current_version, d.update_status, d.last_seen, d.enrolled_at, c.thumbprint, c.not_after,
                   coalesce((select array_agg(a.kind || ': ' || a.detail order by a.at desc) from device_management.alerts a where a.device_id = d.id), '{}')
            from device_management.devices d left join device_management.certificates c on c.device_id = d.id
            where d.tenant_id = $1 order by d.store_id, d.enrolled_at
            """);
        command.Parameters.AddWithValue(tenant);
        var list = new List<DeviceView>();
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            DateTimeOffset? notAfter = r.IsDBNull(9) ? null : r.GetFieldValue<DateTimeOffset>(9);
            DateTimeOffset? lastSeen = r.IsDBNull(6) ? null : r.GetFieldValue<DateTimeOffset>(6);
            var active = r.GetString(2) == nameof(DeviceStatus.Active);
            list.Add(new DeviceView(
                r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(5), lastSeen,
                r.IsDBNull(8) ? null : r.GetString(8), notAfter, notAfter is null ? null : CertificateLifecycle.Assess(notAfter.Value, now).ToString(),
                active && now - (lastSeen ?? r.GetFieldValue<DateTimeOffset>(7)) > Device.SilenceThreshold,
                r.GetFieldValue<string[]>(10)));
        }

        return list;
    }

    // --- rollouts --------------------------------------------------------------------

    public async Task StartRolloutAsync(Release release, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        var now = time.GetUtcNow();
        await using var command = db.Source.CreateCommand(
            "insert into device_management.rollouts (version, package_url, sha256, signature, ring, ring_since, created_at) values ($1, $2, $3, $4, $5, $6, $6)");
        command.Parameters.AddWithValue(release.Version);
        command.Parameters.AddWithValue(release.PackageUrl.ToString());
        command.Parameters.AddWithValue(release.Sha256);
        command.Parameters.AddWithValue(release.Signature);
        command.Parameters.AddWithValue(nameof(Ring.Internal));
        command.Parameters.AddWithValue(now);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<Rollout?> RolloutAsync(string version, CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand(
            "select version, package_url, sha256, signature, ring, ring_since from device_management.rollouts where version = $1");
        command.Parameters.AddWithValue(version);
        await using var r = await command.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? Read(r) : null;
    }

    /// <summary>The newest release whose rollout has reached this device's ring.</summary>
    public async Task<Release?> TargetForAsync(Ring ring, CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand(
            "select version, package_url, sha256, signature, ring, ring_since from device_management.rollouts order by created_at desc");
        await using var r = await command.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var rollout = Read(r);
            if (rollout.Ring >= ring) return rollout.Release;
        }

        return null;
    }

    public async Task<RingHealth> HealthAsync(Rollout rollout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rollout);
        await using var command = db.Source.CreateCommand("""
            select count(*),
                   count(*) filter (where current_version = $2),
                   count(*) filter (where update_status in ('Failed', 'RolledBack'))
            from device_management.devices where status = 'Active' and ring = $1
            """);
        command.Parameters.AddWithValue(rollout.Ring.ToString());
        command.Parameters.AddWithValue(rollout.Release.Version);
        await using var r = await command.ExecuteReaderAsync(ct);
        await r.ReadAsync(ct);
        return new RingHealth((int)r.GetInt64(0), (int)r.GetInt64(1), (int)r.GetInt64(2));
    }

    public async Task PromoteAsync(string version, Ring next, CancellationToken ct = default)
    {
        await using var command = db.Source.CreateCommand("update device_management.rollouts set ring = $2, ring_since = $3 where version = $1");
        command.Parameters.AddWithValue(version);
        command.Parameters.AddWithValue(next.ToString());
        command.Parameters.AddWithValue(time.GetUtcNow());
        await command.ExecuteNonQueryAsync(ct);
    }

    private static Rollout Read(NpgsqlDataReader r) => new(
        new Release(r.GetString(0), new Uri(r.GetString(1)), r.GetString(2), r.GetString(3)), Enum.Parse<Ring>(r.GetString(4)), r.GetFieldValue<DateTimeOffset>(5));
}
