using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using RetailFlow.Platform.Persistence;
using Testcontainers.PostgreSql;

namespace RetailFlow.IntegrationTests.Platform;

/// <summary>
/// ADR-0010: the partition job on a real Postgres - the months ahead made, rows that fell into
/// DEFAULT moved into their month, the tenant policy on the new partition, old months archived.
/// </summary>
public sealed class PartitionMaintenanceTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private NpgsqlDataSource _owner = null!;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        _owner = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        await Sql("""
            create schema shop;
            create table shop.sales (
                id uuid not null, tenant_id uuid not null, business_date date not null, total numeric not null,
                primary key (id, business_date)
            ) partition by range (business_date);
            create table shop.sales_2025_10 partition of shop.sales for values from ('2025-10-01') to ('2025-11-01');
            create table shop.sales_2026_12 partition of shop.sales for values from ('2026-12-01') to ('2027-01-01');
            create table shop.sales_default partition of shop.sales default;
            alter table shop.sales enable row level security;
            insert into shop.sales values
                (gen_random_uuid(), gen_random_uuid(), '2027-01-02', 10),
                (gen_random_uuid(), gen_random_uuid(), '2027-01-31', 20),
                (gen_random_uuid(), gen_random_uuid(), '2027-06-10', 30);
            """);
    }

    private PartitionMaintenance Job(PartitionSettings? settings = null) =>
        new(_owner, settings ?? new PartitionSettings(), _time, NullLogger<PartitionMaintenance>.Instance);

    [Fact]
    public async Task TheComingMonths_GetTheirPartition_AndTheRowsAlreadyInDefaultMoveIn()
    {
        var report = await Job().RunAsync();

        Assert.Equal(["shop.sales_2027_01", "shop.sales_2027_02", "shop.sales_2027_03"], report.Created);
        Assert.Equal(2, report.RowsMovedFromDefault);
        Assert.Equal(2L, await Scalar("select count(*) from shop.sales_2027_01"));
        Assert.Equal(1L, await Scalar("select count(*) from shop.sales_default")); // June: beyond the months ahead
        Assert.Equal(3L, await Scalar("select count(*) from shop.sales"));       // nothing lost or doubled
    }

    [Fact]
    public async Task ANewPartition_GetsTheTenantPolicy_WhenItsParentHasRowSecurity()
    {
        await Job().RunAsync();

        Assert.True((bool)(await Scalar("select relrowsecurity from pg_class where oid = 'shop.sales_2027_02'::regclass"))!);
        Assert.Equal(1L, await Scalar("select count(*) from pg_policy where polrelid = 'shop.sales_2027_02'::regclass and polname = 'tenant_isolation'"));
    }

    [Fact]
    public async Task MonthsPastTheRetention_AreArchived_NotDropped()
    {
        var report = await Job(new PartitionSettings { RetentionMonths = 13 }).RunAsync();

        Assert.Equal(["shop.sales_2025_10"], report.Archived);
        Assert.Equal(0L, await Scalar("select count(*) from pg_inherits where inhrelid = 'archive.shop__sales_2025_10'::regclass"));
        Assert.NotNull(await Scalar("select to_regclass('archive.shop__sales_2025_10')::text"));
        Assert.Null(await Scalar("select to_regclass('shop.sales_2025_10')::text"));
    }

    [Fact]
    public async Task ASecondRun_ChangesNothing()
    {
        await Job().RunAsync();

        var again = await Job().RunAsync();

        Assert.Empty(again.Created);
        Assert.Empty(again.Archived);
        Assert.Equal(0, again.RowsMovedFromDefault);
    }

    private async Task Sql(string sql)
    {
        await using var command = _owner.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> Scalar(string sql)
    {
        await using var command = _owner.CreateCommand(sql);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    public async Task DisposeAsync()
    {
        await _owner.DisposeAsync();
        await _postgres.DisposeAsync();
    }
}
