using Amazon.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Parquet;
using RetailFlow.Api.Archive;
using RetailFlow.Platform.Persistence;
using Testcontainers.PostgreSql;

namespace RetailFlow.IntegrationTests.Platform;

/// <summary>
/// ADR-0010's cold tier on a real Postgres and a real S3-compatible store: the partition job
/// archives a month, the exporter writes it to Parquet, verifies it and records it - every
/// tenant's rows, whatever the row security, each column with its own type.
/// </summary>
public sealed class PartitionExportTests : IAsyncLifetime, IDisposable
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly IContainer _s3 = new ContainerBuilder("chrislusf/seaweedfs:3.85")
        .WithCommand("server", "-s3", "-dir=/data")
        .WithPortBinding(8333, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8333).ForPath("/").ForStatusCode(System.Net.HttpStatusCode.OK)))
        .Build();

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
    private NpgsqlDataSource _owner = null!;
    private AmazonS3Client _s3Client = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _s3.StartAsync());
        _owner = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        _s3Client = new AmazonS3Client("dev", "dev", new AmazonS3Config { ServiceURL = $"http://{_s3.Hostname}:{_s3.GetMappedPublicPort(8333)}", ForcePathStyle = true });
        await Sql("""
            create schema shop;
            create table shop.sales (
                id uuid not null, tenant_id uuid not null, business_date date not null, total numeric(12, 2) not null,
                items int not null, closed_at timestamptz, voided boolean not null default false, payload jsonb,
                primary key (id, business_date)
            ) partition by range (business_date);
            create table shop.sales_2025_10 partition of shop.sales for values from ('2025-10-01') to ('2025-11-01');
            create table shop.sales_default partition of shop.sales default;
            alter table shop.sales enable row level security;
            alter table shop.sales_2025_10 enable row level security;
            alter table shop.sales_2025_10 force row level security;
            create policy tenant_isolation on shop.sales_2025_10 using (tenant_id = nullif(current_setting('app.tenant_id', true), '')::uuid);
            insert into shop.sales_2025_10
            select gen_random_uuid(), case when i % 2 = 0 then '0196a1d4-0000-7000-8000-000000000001'::uuid else '0196a1d4-0000-7000-8000-000000000002'::uuid end,
                   date '2025-10-01' + (i % 31), (i * 1.25)::numeric(12, 2), i % 7, timestamptz '2025-10-01 12:00:00+00' + i * interval '1 minute',
                   i % 10 = 0, case when i % 3 = 0 then null else jsonb_build_object('n', i) end
            from generate_series(1, 1200) i;
            insert into shop.sales_2025_10 (id, tenant_id, business_date, total, items) values
                (gen_random_uuid(), '0196a1d4-0000-7000-8000-000000000001', '2025-10-31', 99999999.99, 0);
            """);
    }

    private PartitionExporter Exporter(bool drop = false, int rowGroup = 500) => new(
        _owner, _s3Client, new ArchiveExportSettings { Enabled = true, Bucket = "rf-archive-test", DropAfterExport = drop, RowGroupSize = rowGroup },
        _time, NullLogger<PartitionExporter>.Instance);

    [Fact]
    public async Task AnArchivedMonth_GoesToParquet_Verified_WithEveryTenantsRows_AndOnlyOnce()
    {
        await new PartitionMaintenance(_owner, new PartitionSettings(), _time, NullLogger<PartitionMaintenance>.Instance).RunAsync();
        Assert.Equal(1201L, await Scalar("select count(*) from archive.shop__sales_2025_10"));

        var result = Assert.Single(await Exporter().RunAsync());

        Assert.Equal(("shop__sales_2025_10", "partitions/shop.sales/2025_10.parquet", 1201L, false), (result.Table, result.ObjectKey, result.Rows, result.Dropped));
        Assert.Equal(1L, await Scalar("select count(*) from archive.exports where table_name = 'shop__sales_2025_10' and row_count = 1201"));
        Assert.Equal(1201L, await Scalar("select count(*) from archive.shop__sales_2025_10")); // kept: discarding is the operator's call

        // The file itself: three row groups of at most 500, every column with its type and its nulls.
        using var file = new MemoryStream();
        using (var stored = await _s3Client.GetObjectAsync("rf-archive-test", result.ObjectKey))
        {
            await stored.ResponseStream.CopyToAsync(file);
        }

        file.Position = 0;
        await using var reader = await ParquetReader.CreateAsync(file);
        Assert.Equal(3, reader.RowGroupCount);
        Assert.Equal(["id", "tenant_id", "business_date", "total", "items", "closed_at", "voided", "payload"], reader.Schema.DataFields.Select(f => f.Name));
        var fields = reader.Schema.DataFields;
        Assert.Equal((typeof(DateTime), typeof(decimal), typeof(bool)), (fields[2].ClrType, fields[3].ClrType, fields[6].ClrType));
        var totals = new List<decimal>();
        var nullPayloads = 0;
        for (var g = 0; g < reader.RowGroupCount; g++)
        {
            using var group = reader.OpenRowGroupReader(g);
            var total = new decimal?[group.RowCount];
            await group.ReadAsync(fields[3], total.AsMemory());
            totals.AddRange(total.Select(v => v!.Value));
            var payload = new string?[group.RowCount];
            await group.ReadAsync(fields[7], payload.AsMemory());
            nullPayloads += payload.Count(p => p is null);
        }

        Assert.Equal(1201, totals.Count);
        Assert.Equal(401L, (long)nullPayloads); // every third row, plus the one inserted without

        Assert.Equal((decimal)(await Scalar("select sum(total) from archive.shop__sales_2025_10"))!, totals.Sum());
        Assert.Contains(99999999.99m, totals);

        Assert.Empty(await Exporter().RunAsync()); // already exported: never twice
    }

    [Fact]
    public async Task WithDropAfterExport_TheTableLeavesTheDatabase_OnlyAfterTheFileIsVerified()
    {
        await new PartitionMaintenance(_owner, new PartitionSettings(), _time, NullLogger<PartitionMaintenance>.Instance).RunAsync();

        var result = Assert.Single(await Exporter(drop: true).RunAsync());

        Assert.True(result.Dropped);
        Assert.Equal(0L, await Scalar("select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname = 'archive' and c.relname = 'shop__sales_2025_10'"));
        Assert.Equal(1L, await Scalar("select count(*) from archive.exports where table_name = 'shop__sales_2025_10' and dropped_at is not null"));
        var stored = await _s3Client.GetObjectMetadataAsync("rf-archive-test", result.ObjectKey);
        Assert.Equal(result.Bytes, stored.ContentLength);
    }

    [Theory]
    [InlineData("shop__sales_2025_10", "partitions/shop.sales/2025_10.parquet")]
    [InlineData("stock_ledger__movements_2024_01", "partitions/stock_ledger.movements/2024_01.parquet")]
    [InlineData("loose_table", "partitions/loose_table.parquet")]
    public void TheObjectKey_FollowsTheArchiveName(string table, string key) => Assert.Equal(key, PartitionExporter.ObjectKey(table));

    public void Dispose() => _s3Client?.Dispose();

    public async Task DisposeAsync()
    {
        await _owner.DisposeAsync();
        await _postgres.DisposeAsync();
        await _s3.DisposeAsync();
    }

    private async Task Sql(string sql)
    {
        await using var command = _owner.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<object?> Scalar(string sql)
    {
        await using var command = _owner.CreateCommand(sql);
        return await command.ExecuteScalarAsync();
    }
}
