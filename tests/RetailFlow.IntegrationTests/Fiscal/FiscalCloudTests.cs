extern alias fiscalhost;

using Amazon.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using RetailFlow.Fiscal.Archive;
using fiscalhost::RetailFlow.Fiscal.Host;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.SharedKernel.Identity;
using Testcontainers.PostgreSql;

namespace RetailFlow.IntegrationTests.Fiscal;

/// <summary>Number leasing on real Postgres; XML archive on a real S3-compatible store.</summary>
public sealed class FiscalCloudTests : IAsyncLifetime, IDisposable
{
    private static readonly TenantId Tenant = TenantId.From(Guid.CreateVersion7());
    private const string Cnpj = "12345678000195";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly IContainer _s3 = new ContainerBuilder("chrislusf/seaweedfs:3.85")
        .WithCommand("server", "-s3", "-dir=/data")
        .WithPortBinding(8333, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8333).ForPath("/").ForStatusCode(System.Net.HttpStatusCode.OK)))
        .Build();

    private NpgsqlDataSource _db = null!;
    private NumberRangeAllocator _allocator = null!;
    private AmazonS3Client _s3Client = null!;
    private S3XmlArchive _archive = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _s3.StartAsync());
        _db = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        _allocator = new NumberRangeAllocator(_db, new FakeTimeProvider(DateTimeOffset.UtcNow));
        await _allocator.EnsureSchemaAsync();

        var options = new ObjectStorageOptions { ServiceUrl = new Uri($"http://{_s3.Hostname}:{_s3.GetMappedPublicPort(8333)}"), Bucket = "fiscal-xml" };
        _s3Client = new AmazonS3Client(options.AccessKey, options.SecretKey, new AmazonS3Config { ServiceURL = options.ServiceUrl.ToString(), ForcePathStyle = true });
        await _s3Client.PutBucketAsync(options.Bucket);
        _archive = new S3XmlArchive(_s3Client, options);
    }

    public void Dispose() => _s3Client?.Dispose();

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _s3.DisposeAsync().AsTask());
    }

    [Fact]
    public async Task ConcurrentLeases_AreDisjoint_AndContiguous()
    {
        var leases = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            _allocator.LeaseAsync(Tenant, Cnpj, 65, 1, DeviceId.From(Guid.CreateVersion7()), 500)));

        var ordered = leases.OrderBy(l => l.Start).ToList();
        Assert.Equal(1, ordered[0].Start);
        for (var i = 1; i < ordered.Count; i++) Assert.Equal(ordered[i - 1].End + 1, ordered[i].Start);
        Assert.Equal(10_000, ordered[^1].End);
    }

    [Fact]
    public async Task AnOverlap_IsImpossible_EvenWritingByHand()
    {
        var lease = await _allocator.LeaseAsync(Tenant, Cnpj, 65, 2, DeviceId.From(Guid.CreateVersion7()), 100);

        await using var command = _db.CreateCommand(
            "insert into fiscal.number_leases (tenant_id, cnpj, model, series, device_id, range_start, range_end, leased_at) " +
            "values (@t, @c, 65, 2, @d, @s, @e, now())");
        command.Parameters.AddWithValue("t", Tenant.Value);
        command.Parameters.AddWithValue("c", Cnpj);
        command.Parameters.AddWithValue("d", Guid.CreateVersion7());
        command.Parameters.AddWithValue("s", lease.Start + 50);
        command.Parameters.AddWithValue("e", lease.End + 50);

        var ex = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.ExclusionViolation, ex.SqlState);
    }

    [Fact]
    public async Task SeriesAreIndependent()
    {
        var a = await _allocator.LeaseAsync(Tenant, Cnpj, 65, 3, DeviceId.From(Guid.CreateVersion7()), 10);
        var b = await _allocator.LeaseAsync(Tenant, Cnpj, 65, 4, DeviceId.From(Guid.CreateVersion7()), 10);

        Assert.Equal((1L, 1L), (a.Start, b.Start));
    }

    [Fact]
    public async Task TheArchive_IsWriteOnce()
    {
        var issued = new DateTimeOffset(2026, 11, 15, 10, 30, 0, TimeSpan.FromHours(-3));
        var key = AccessKey.Compose(35, issued, Cnpj, 65, 1, 1457, EmissionMode.Normal, 12345678);
        const string xml = "<nfeProc>authorized</nfeProc>";

        var path = await _archive.StoreAsync(Tenant, key, issued, xml);
        var again = await _archive.StoreAsync(Tenant, key, issued, xml); // a retried archive job

        Assert.Equal($"{Tenant.Value}/{Cnpj}/2026/11/{key.Value}.xml", path);
        Assert.Equal(path, again);
        Assert.Equal(xml, await _archive.ReadAsync(path));
        await Assert.ThrowsAsync<ArchiveConflictException>(() => _archive.StoreAsync(Tenant, key, issued, "<nfeProc>tampered</nfeProc>"));
    }
}
