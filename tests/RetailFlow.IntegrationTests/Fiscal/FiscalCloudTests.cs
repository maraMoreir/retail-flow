extern alias fiscalhost;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Amazon.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using RetailFlow.Fiscal.Archive;
using fiscalhost::RetailFlow.Fiscal.Host;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Signing;
using RetailFlow.Fiscal.Taxation;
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
    private FiscalDocumentStore _documents = null!;
    private NfceArchiveIntake _intake = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _s3.StartAsync());
        _db = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        _allocator = new NumberRangeAllocator(new RetailFlow.Platform.Tenancy.TenantDatabase(_postgres.GetConnectionString(), null), new FakeTimeProvider(DateTimeOffset.UtcNow));
        await _allocator.EnsureSchemaAsync();

        var options = new ObjectStorageOptions { ServiceUrl = new Uri($"http://{_s3.Hostname}:{_s3.GetMappedPublicPort(8333)}"), Bucket = "fiscal-xml" };
        _s3Client = new AmazonS3Client(options.AccessKey, options.SecretKey, new AmazonS3Config { ServiceURL = options.ServiceUrl.ToString(), ForcePathStyle = true });
        await _s3Client.PutBucketAsync(options.Bucket);
        _archive = new S3XmlArchive(_s3Client, options);
        _documents = new FiscalDocumentStore(new RetailFlow.Platform.Tenancy.TenantDatabase(_postgres.GetConnectionString(), null));
        await _documents.EnsureSchemaAsync();
        await _documents.EnsureSchemaAsync(); // the host runs it on every start
        _intake = new NfceArchiveIntake(_archive, _documents);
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

    private static readonly DateTimeOffset SoldAt = new(2026, 11, 15, 10, 30, 0, TimeSpan.FromHours(-3));

    /// <summary>A one-item NFC-e, signed with a throwaway A1 - what the store holds once SEFAZ authorised it.</summary>
    private static (AccessKey Key, string Xml) SignedNfce(long number)
    {
        var store = new StoreTaxProfile("SP", TaxRegime.Normal, PisCofinsRegime.NonCumulative);
        var coffee = new TaxClassification("09012100", null, 0, "5102", IcmsTreatment.Taxed, 18m);
        var item = new NfceItem("C", null, "CAFE 500G", "UN", 2, 9.90m, 19.80m, 0m, coffee,
            TaxEngine.ComputeItem(new TaxableItem(1, "C", 19.80m, coffee), store, IbsCbsRates.TestYear2026));
        var document = new NfceDocument(
            new Emitter(Cnpj, "LOJA DEMO LTDA", "123456789110", 3, new Address("Rua A", "100", "Centro", 3550308, "Sao Paulo", "SP", "01001000"), StateCode: 35),
            Series: 1, number, RandomCode: 12345678, SoldAt, EmissionMode.Normal, NfceDocument.Homologation,
            [item], [new NfcePayment(PaymentCode.Cash, 20m)], Change: 0.20m);

        using var rsa = RSA.Create(2048);
        using var a1 = new CertificateRequest("CN=LOJA DEMO LTDA:" + Cnpj, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var signed = NfeSigner.Sign(NfceXmlBuilder.Build(document), a1);
        return (document.Key, signed.Document.ToString(System.Xml.Linq.SaveOptions.DisableFormatting));
    }

    [Fact]
    public async Task AnAuthorisedNfce_IsArchivedOnce_AndFoundByItsSale()
    {
        var (key, xml) = SignedNfce(2001);
        var sale = Guid.CreateVersion7();
        var upload = new NfceUpload(Guid.CreateVersion7(), key.Value, sale, SoldAt, "135260000012345", xml);

        var first = await _intake.AcceptAsync(Tenant, upload);
        var again = await _intake.AcceptAsync(Tenant, upload); // the store did not hear the first answer

        Assert.Equal(IntakeOutcome.Archived, first.Outcome);
        Assert.Equal(first, again);
        Assert.Equal(first.XmlUri, await _documents.AuthorizedNfceOfSaleAsync(Tenant, sale));
        Assert.Equal(xml, await _archive.ReadAsync(first.XmlUri!));
        await using var count = _db.CreateCommand("select count(*) from fiscal.documents where access_key = @k");
        count.Parameters.AddWithValue("k", key.Value);
        Assert.Equal(1L, await count.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ADocumentAlteredAfterSigning_OrUnderAnotherKey_IsRefused()
    {
        var (key, xml) = SignedNfce(2002);
        var (otherKey, _) = SignedNfce(2003);
        var sale = Guid.CreateVersion7();

        var tampered = await _intake.AcceptAsync(Tenant, new NfceUpload(Guid.CreateVersion7(), key.Value, sale, SoldAt, "1",
            xml.Replace("<vNF>19.80</vNF>", "<vNF>1.98</vNF>", StringComparison.Ordinal)));
        var mislabelled = await _intake.AcceptAsync(Tenant, new NfceUpload(Guid.CreateVersion7(), otherKey.Value, sale, SoldAt, "1", xml));

        Assert.Equal((IntakeOutcome.Invalid, IntakeOutcome.Invalid), (tampered.Outcome, mislabelled.Outcome));
        Assert.Null(await _documents.AuthorizedNfceOfSaleAsync(Tenant, sale));
    }

    [Fact]
    public async Task ADifferentDocument_UnderAKeyAlreadyArchived_IsAConflict()
    {
        var (key, xml) = SignedNfce(2004);
        await _intake.AcceptAsync(Tenant, new NfceUpload(Guid.CreateVersion7(), key.Value, Guid.CreateVersion7(), SoldAt, "1", xml));

        var (_, resigned) = SignedNfce(2004); // same key, another signature: other bytes
        var verdict = await _intake.AcceptAsync(Tenant, new NfceUpload(Guid.CreateVersion7(), key.Value, Guid.CreateVersion7(), SoldAt, "1", resigned));

        Assert.Equal(IntakeOutcome.Conflict, verdict.Outcome);
    }
}
