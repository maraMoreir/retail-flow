extern alias fiscalhost;

using System.Net.Http.Json;
using System.Xml.Linq;
using Amazon.S3;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using RetailFlow.Fiscal.Archive;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.Fiscal.Signing;
using RetailFlow.SharedKernel.Identity;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;
using Wolverine;
using fiscalhost::RetailFlow.Fiscal.Host;
using FiscalProgram = fiscalhost::Program;

namespace RetailFlow.IntegrationTests.Fiscal;

/// <summary>
/// The real Fiscal container - Wolverine on RabbitMQ with its Postgres outbox, the archive on
/// an S3-compatible store - with only the far ends replaced: the A1 vault and SEFAZ.
/// </summary>
public sealed class FiscalHostFixture : IAsyncLifetime, IDisposable
{
    public static readonly Guid Tenant = Guid.CreateVersion7();

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("rabbitmq:4-management-alpine").Build();
    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").Build();
    private readonly IContainer _s3 = new ContainerBuilder("chrislusf/seaweedfs:3.85")
        .WithCommand("server", "-s3", "-dir=/data")
        .WithPortBinding(8333, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8333).ForPath("/").ForStatusCode(System.Net.HttpStatusCode.OK)))
        .Build();

    private WebApplicationFactory<FiscalProgram> _factory = null!;

    public TestVault Vault { get; } = new();

    public ScriptedSefaz Sefaz { get; } = new();

    public NpgsqlDataSource Db { get; private set; } = null!;

    public IServiceProvider Services => _factory.Services;

    public HttpClient Client() => _factory.CreateClient();

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbitMq.StartAsync(), _redis.StartAsync(), _s3.StartAsync());
        var storage = new Uri($"http://{_s3.Hostname}:{_s3.GetMappedPublicPort(8333)}");
        using (var s3 = new AmazonS3Client("dev", "dev", new AmazonS3Config { ServiceURL = storage.ToString(), ForcePathStyle = true }))
        {
            await s3.PutBucketAsync("fiscal-xml");
        }

        Db = NpgsqlDataSource.Create(_postgres.GetConnectionString());
        _factory = new WebApplicationFactory<FiscalProgram>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());
            builder.UseSetting("RabbitMq:Uri", _rabbitMq.GetConnectionString());
            builder.UseSetting("Redis:ConnectionString", _redis.GetConnectionString());
            builder.UseSetting("ObjectStorage:ServiceUrl", storage.ToString());
            builder.UseSetting("Tenancy:TenantId", Tenant.ToString());
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<ICertificateVault>(Vault);
                services.AddSingleton<ISefazClients>(Sefaz);
            });
        });
        _ = _factory.Server; // boot: schemas, Wolverine, the queue binding
    }

    public void Dispose() => Vault.Dispose();

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await Db.DisposeAsync();
        await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _rabbitMq.DisposeAsync().AsTask(), _redis.DisposeAsync().AsTask(), _s3.DisposeAsync().AsTask());
    }
}

/// <summary>
/// ADR-0017 + ADR-0006 in the cloud: a completed return becomes an NF-e of return, built from
/// the store's archived NFC-e, numbered once, never sent blind after a timeout, archived with
/// its protocol - and a rejection stops for a person instead of looping.
/// </summary>
public sealed class ReturnNfeIssuanceTests(FiscalHostFixture host) : IClassFixture<FiscalHostFixture>
{
    private static long _number = 4000;

    private readonly ScriptedSefaz _sefaz = new();

    /// <summary>The issuer on the host's own stores, with a SEFAZ of this test's own; each test works under its own tenant.</summary>
    private ReturnNfeIssuer Issuer() => new(
        host.Services.GetRequiredService<FiscalDocumentStore>(), host.Services.GetRequiredService<IXmlArchive>(),
        host.Services.GetRequiredService<NumberRangeAllocator>(), host.Vault, _sefaz, new ReturnNfeOptions(),
        new FakeTimeProvider(new DateTimeOffset(2026, 11, 20, 18, 0, 0, TimeSpan.Zero)), NullLogger<ReturnNfeIssuer>.Instance);

    /// <summary>The store's authorised NFC-e, in the archive. Under the host's tenant it goes the way the Cloud Sync Worker sends it: over HTTP.</summary>
    private async Task<(Guid SaleId, AccessKey Key)> SoldAndArchivedAsync(TenantId tenant)
    {
        var (key, xml) = FiscalSamples.SignedNfce(host.Vault.A1, Interlocked.Increment(ref _number));
        var sale = Guid.CreateVersion7();
        var upload = new NfceUpload(Guid.CreateVersion7(), key.Value, sale, FiscalSamples.SoldAt, "135260000000001", xml);

        if (tenant.Value == FiscalHostFixture.Tenant)
        {
            using var client = host.Client();
            using var response = await client.PostAsJsonAsync("/fiscal/v1/documents", upload);
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        }
        else
        {
            var verdict = await host.Services.GetRequiredService<NfceArchiveIntake>().AcceptAsync(tenant, upload);
            Assert.Equal(IntakeOutcome.Archived, verdict.Outcome);
        }

        return (sale, key);
    }

    private async Task<T?> ScalarAsync<T>(string sql, TenantId tenant, Guid returnId)
    {
        await using var command = host.Db.CreateCommand(sql);
        command.Parameters.AddWithValue("t", tenant.Value);
        command.Parameters.AddWithValue("r", returnId);
        return await command.ExecuteScalarAsync() is T value ? value : default;
    }

    private async Task<long> NumbersTakenAsync(TenantId tenant)
    {
        await using var command = host.Db.CreateCommand("select count(*) from fiscal.number_leases where tenant_id = @t and model = 55");
        command.Parameters.AddWithValue("t", tenant.Value);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task OnTheBus_AReturn_BecomesAnAuthorisedNfe_ArchivedWithItsProtocol()
    {
        var tenant = TenantId.From(FiscalHostFixture.Tenant);
        var (sale, nfceKey) = await SoldAndArchivedAsync(tenant);
        var completed = FiscalSamples.Returned(tenant.Value, sale);

        // As the Api's outbox does: onto the integration-events exchange, and from there to this host's queue.
        await using (var scope = host.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMessageBus>().PublishAsync(completed);
        }

        string? uri = null;
        for (var i = 0; i < 60 && uri is null; i++)
        {
            await Task.Delay(500);
            uri = await ScalarAsync<string>(
                "select xml_uri from fiscal.documents where tenant_id = @t and reference_id = @r and status = 'authorized'", tenant, completed.ReturnId);
        }

        Assert.NotNull(uri);
        var archived = XDocument.Parse((await host.Services.GetRequiredService<IXmlArchive>().ReadAsync(uri))!);
        var ns = NfceXmlBuilder.Ns;
        Assert.Equal("nfeProc", archived.Root!.Name.LocalName);
        Assert.Single(archived.Root.Elements(ns + "protNFe"));
        Assert.Equal(nfceKey.Value, (string)archived.Descendants(ns + "refNFe").Single());
        Assert.Equal(("55", "4"), ((string)archived.Descendants(ns + "mod").Single(), (string)archived.Descendants(ns + "finNFe").Single()));
        Assert.Equal("12345678909", (string)archived.Descendants(ns + "dest").Single().Element(ns + "CPF")!);
        Assert.True(NfeSigner.Verify(new XDocument(archived.Root.Element(ns + "NFe"))));
        Assert.Null(await ScalarAsync<string>("select pending_xml from fiscal.documents where tenant_id = @t and reference_id = @r", tenant, completed.ReturnId));
    }

    [Fact]
    public async Task ARedeliveredReturn_GetsNoSecondNumber_AndNoSecondCall()
    {
        var tenant = TenantId.From(Guid.CreateVersion7());
        var (sale, _) = await SoldAndArchivedAsync(tenant);
        var completed = FiscalSamples.Returned(tenant.Value, sale);

        var first = await Issuer().IssueAsync(completed);
        var redelivered = await Issuer().IssueAsync(completed);

        Assert.Equal((ReturnNfeOutcome.Authorized, ReturnNfeOutcome.Authorized), (first, redelivered));
        Assert.Equal(1, _sefaz.Authorizations);
        Assert.Equal(1L, await NumbersTakenAsync(tenant));
    }

    [Fact]
    public async Task BeforeTheStoreArchivedItsNfce_TheNfeWaits_WithoutTakingANumber()
    {
        var tenant = TenantId.From(Guid.CreateVersion7());

        await Assert.ThrowsAsync<ReturnNfeNotReadyException>(() => Issuer().IssueAsync(FiscalSamples.Returned(tenant.Value, Guid.CreateVersion7())));

        Assert.Equal(0L, await NumbersTakenAsync(tenant));
        Assert.Equal(0, _sefaz.Authorizations);
    }

    [Fact]
    public async Task AfterATimeout_TheKeyIsConsulted_NotSentAgain()
    {
        var tenant = TenantId.From(Guid.CreateVersion7());
        var (sale, _) = await SoldAndArchivedAsync(tenant);
        var completed = FiscalSamples.Returned(tenant.Value, sale);
        _sefaz.Authorize.Enqueue(SefazAnswer.Unreachable("TaskCanceledException"));

        await Assert.ThrowsAsync<ReturnNfeNotReadyException>(() => Issuer().IssueAsync(completed));
        Assert.Equal("indeterminate", await ScalarAsync<string>(
            "select status from fiscal.documents where tenant_id = @t and reference_id = @r", tenant, completed.ReturnId));

        _sefaz.ConsultAnswer = ScriptedSefaz.Authorized; // it did get there
        var retried = await Issuer().IssueAsync(completed);

        Assert.Equal(ReturnNfeOutcome.Authorized, retried);
        Assert.Equal((1, 1), (_sefaz.Authorizations, _sefaz.Consultations));
        Assert.Equal(1L, await NumbersTakenAsync(tenant));
    }

    [Fact]
    public async Task ARejection_IsRecordedWithItsReason_AndNotRetried()
    {
        var tenant = TenantId.From(Guid.CreateVersion7());
        var (sale, _) = await SoldAndArchivedAsync(tenant);
        var completed = FiscalSamples.Returned(tenant.Value, sale);
        _sefaz.Authorize.Enqueue(new SefazAnswer(true, 225, "Rejeicao: Falha no Schema XML da NF-e"));

        var outcome = await Issuer().IssueAsync(completed);
        var again = await Issuer().IssueAsync(completed);

        Assert.Equal((ReturnNfeOutcome.Rejected, ReturnNfeOutcome.Rejected), (outcome, again));
        Assert.Equal(1, _sefaz.Authorizations);
        Assert.Equal("225", await ScalarAsync<string>(
            "select sefaz_status from fiscal.documents where tenant_id = @t and reference_id = @r", tenant, completed.ReturnId));
    }
}
