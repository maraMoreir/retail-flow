using RetailFlow.Platform.Tenancy;
using Npgsql;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Fiscal.Host;

public sealed record NumberLease(Guid DeviceId, int Model, int Series, long Start, long End, DateTimeOffset LeasedAt);

/// <summary>
/// Leases fiscal number ranges to devices (ADR-0006, partitioning pillar). The cursor of
/// each issuer/model/series advances atomically in one UPDATE ... RETURNING, so two
/// devices asking at once get disjoint blocks without any lock held across requests -
/// and an exclusion constraint makes an overlap impossible even if this code were wrong.
/// </summary>
public sealed class NumberRangeAllocator(TenantDatabase database, TimeProvider time)
{
    public const int MaxBlock = 10_000;

    /// <summary>Idempotent DDL for the fiscal schema's leasing tables.</summary>
    public const string Schema = """
        create schema if not exists fiscal;
        create extension if not exists btree_gist;

        create table if not exists fiscal.number_cursors (
            tenant_id uuid    not null,
            cnpj      text    not null,
            model     int     not null,
            series    int     not null,
            next      bigint  not null check (next between 1 and 1000000000),
            primary key (tenant_id, cnpj, model, series)
        );

        create table if not exists fiscal.number_leases (
            tenant_id   uuid        not null,
            cnpj        text        not null,
            model       int         not null,
            series      int         not null,
            device_id   uuid        not null,
            range_start bigint      not null,
            range_end   bigint      not null check (range_end >= range_start),
            leased_at   timestamptz not null,
            primary key (tenant_id, cnpj, model, series, range_start),
            constraint number_leases_disjoint exclude using gist (
                tenant_id with =, cnpj with =, model with =, series with =,
                int8range(range_start, range_end, '[]') with &&)
        );
        """;

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var command = database.System.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<NumberLease> LeaseAsync(TenantId tenant, string cnpj, int model, int series, DeviceId device, int size, CancellationToken cancellationToken = default)
    {
        if (size is < 1 or > MaxBlock) throw new ArgumentOutOfRangeException(nameof(size), size, $"A block has 1 to {MaxBlock} numbers.");

        await using var scoped = await database.For(tenant).BeginAsync(cancellationToken);
        var (connection, transaction) = (scoped.Connection, scoped.Transaction);

        await using (var seed = new NpgsqlCommand(
            "insert into fiscal.number_cursors (tenant_id, cnpj, model, series, next) values (@t, @c, @m, @s, 1) on conflict do nothing",
            connection, transaction))
        {
            Bind(seed, tenant, cnpj, model, series);
            await seed.ExecuteNonQueryAsync(cancellationToken);
        }

        long start;
        await using (var advance = new NpgsqlCommand(
            "update fiscal.number_cursors set next = next + @n where tenant_id = @t and cnpj = @c and model = @m and series = @s " +
            "and next + @n - 1 <= 999999999 returning next - @n",
            connection, transaction))
        {
            Bind(advance, tenant, cnpj, model, series);
            advance.Parameters.AddWithValue("n", (long)size);
            start = await advance.ExecuteScalarAsync(cancellationToken) is long s
                ? s
                : throw new InvalidOperationException($"Series {series} is exhausted; open a new series.");
        }

        var lease = new NumberLease(device.Value, model, series, start, start + size - 1, time.GetUtcNow());
        await using (var record = new NpgsqlCommand(
            "insert into fiscal.number_leases (tenant_id, cnpj, model, series, device_id, range_start, range_end, leased_at) " +
            "values (@t, @c, @m, @s, @d, @start, @end, @at)",
            connection, transaction))
        {
            Bind(record, tenant, cnpj, model, series);
            record.Parameters.AddWithValue("d", lease.DeviceId);
            record.Parameters.AddWithValue("start", lease.Start);
            record.Parameters.AddWithValue("end", lease.End);
            record.Parameters.AddWithValue("at", lease.LeasedAt);
            await record.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return lease;
    }

    private static void Bind(NpgsqlCommand command, TenantId tenant, string cnpj, int model, int series)
    {
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.AddWithValue("c", cnpj);
        command.Parameters.AddWithValue("m", model);
        command.Parameters.AddWithValue("s", series);
    }
}
