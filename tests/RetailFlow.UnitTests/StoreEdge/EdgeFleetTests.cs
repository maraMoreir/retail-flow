using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using RetailFlow.DeviceManagement.Enrollment;
using RetailFlow.DeviceManagement.Fleet;
using RetailFlow.StoreEdge.Fiscal;
using RetailFlow.StoreEdge.Fleet;
using RetailFlow.StoreEdge.Storage;

namespace RetailFlow.UnitTests.StoreEdge;

/// <summary>The Edge's half of ADR-0025/0026: identity, token, check-in and the update agent.</summary>
public sealed class EdgeFleetTests : IAsyncLifetime
{
    private static readonly Guid Device = Guid.CreateVersion7();
    private static readonly Guid Store = Guid.CreateVersion7();

    private readonly string _root = Path.Combine(Path.GetTempPath(), "rf-fleet-" + Guid.NewGuid().ToString("N"));
    private readonly string _file;
    private readonly LocalDatabase _db;
    private readonly ManualClock _clock = new(new DateTimeOffset(2026, 11, 15, 3, 0, 0, TimeSpan.Zero));
    private readonly ECDsa _publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public EdgeFleetTests()
    {
        Directory.CreateDirectory(_root);
        _file = Path.Combine(_root, "edge.db");
        _db = EdgeTestDatabase.Create(_file);
    }

    public Task InitializeAsync() => _db.EnsureCreatedAsync();

    public Task DisposeAsync()
    {
        _publisher.Dispose();
        _db.ClearPool();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } // best effort on Windows
        return Task.CompletedTask;
    }

    // --- identity -------------------------------------------------------------------

    [Fact]
    public async Task Enrollment_SendsOnlyThePublicKey_AndKeepsThePrivateOneLocally()
    {
        string? sentKey = null;
        using var gateway = Client(request =>
        {
            var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement;
            sentKey = body.GetProperty("publicKey").GetString();
            return Json(HttpStatusCode.Created, new { deviceId = Device, storeId = Store });
        });
        var identity = new EdgeIdentity(_db, _clock);

        Assert.Equal(Device, await identity.EnrollAsync(gateway, "one-time-token"));

        // The proof it now signs verifies against exactly the key the cloud was given.
        var proof = JsonDocument.Parse(JsonSerializer.Serialize(await identity.ProofAsync())).RootElement;
        Assert.True(DeviceProof.Verify(sentKey!, Device, _clock.GetUtcNow(), proof.GetProperty("nonce").GetString()!, proof.GetProperty("signature").GetString()!, _clock.GetUtcNow()));
        Assert.Equal((Device, Store), await new EdgeIdentity(_db, _clock).CurrentAsync()); // survives a restart
        await Assert.ThrowsAsync<InvalidOperationException>(() => identity.EnrollAsync(gateway, "again"));
    }

    /// <summary>
    /// Seen in development: the cloud's database was lost and the Edge, still enrolled
    /// locally, could neither get a token nor be enrolled again short of deleting its
    /// database - and with it the sales not yet synced.
    /// </summary>
    [Fact]
    public async Task ReEnrollment_TakesANewIdentity_AndKeepsTheLocalData()
    {
        var identity = await EnrolledAsync();
        await using (var connection = await _db.OpenAsync())
        await using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE sales_pending (id TEXT); INSERT INTO sales_pending VALUES ('not-synced-yet')";
            await create.ExecuteNonQueryAsync();
        }

        var newDevice = Guid.CreateVersion7();
        using var gateway = Client(_ => Json(HttpStatusCode.Created, new { deviceId = newDevice, storeId = Store }));

        Assert.Equal(newDevice, await identity.EnrollAsync(gateway, "fresh-token", replace: true));

        Assert.Equal((newDevice, Store), await new EdgeIdentity(_db, _clock).CurrentAsync());
        await using var check = await _db.OpenAsync();
        await using var read = check.CreateCommand();
        read.CommandText = "SELECT id FROM sales_pending";
        Assert.Equal("not-synced-yet", await read.ExecuteScalarAsync());
    }

    [Fact]
    public async Task ReEnrollment_ForAnotherStore_KeepsTheOldIdentity()
    {
        var identity = await EnrolledAsync();
        using var gateway = Client(_ => Json(HttpStatusCode.Created, new { deviceId = Guid.CreateVersion7(), storeId = Guid.CreateVersion7() }));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => identity.EnrollAsync(gateway, "other-store", replace: true));

        Assert.Contains(Store.ToString(), refused.Message, StringComparison.Ordinal);
        Assert.Equal((Device, Store), await new EdgeIdentity(_db, _clock).CurrentAsync());
    }

    [Fact]
    public async Task ACloudThatNoLongerKnowsTheDevice_SaysHowToEnrollAgain()
    {
        var identity = await EnrolledAsync();
        var factory = new Factory(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        using var handler = new DeviceTokenHandler(identity, factory, _clock) { InnerHandler = new Stub(_ => new HttpResponseMessage(HttpStatusCode.OK)) };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://gateway.test/") };

        var failed = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(new Uri("edge/v1/catalog", UriKind.Relative)));

        Assert.Equal(HttpStatusCode.Forbidden, failed.StatusCode);
        Assert.Contains("--reenroll", failed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTokenHandler_ProvesOnce_AndReusesTheTokenUntilNearExpiry()
    {
        var identity = await EnrolledAsync();
        var issued = 0;
        var factory = new Factory(request =>
        {
            Assert.EndsWith("device/v1/token", request.RequestUri!.AbsolutePath, StringComparison.Ordinal);
            issued++;
            return Json(HttpStatusCode.OK, new { accessToken = $"t{issued}", expiresIn = 900 });
        });
        var seen = new List<string?>();
        using var handler = new DeviceTokenHandler(identity, factory, _clock)
        {
            InnerHandler = new Stub(r => { seen.Add(r.Headers.Authorization?.Parameter); return new HttpResponseMessage(HttpStatusCode.OK); }),
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://gateway.test/") };

        await client.GetAsync(new Uri("edge/v1/catalog", UriKind.Relative));
        await client.GetAsync(new Uri("edge/v1/catalog", UriKind.Relative));
        _clock.Advance(TimeSpan.FromMinutes(14)); // inside the two-minute renewal margin
        await client.GetAsync(new Uri("edge/v1/catalog", UriKind.Relative));

        Assert.Equal(["t1", "t1", "t2"], seen);
    }

    [Fact]
    public async Task TheTokenHandler_AlsoSignsSynchronousSends_AsTheOtlpExporterMakesThem()
    {
        var identity = await EnrolledAsync();
        var factory = new Factory(_ => Json(HttpStatusCode.OK, new { accessToken = "t1", expiresIn = 900 }));
        string? seen = null;
        using var handler = new DeviceTokenHandler(identity, factory, _clock)
        {
            InnerHandler = new Stub(r => { seen = r.Headers.Authorization?.Parameter; return new HttpResponseMessage(HttpStatusCode.OK); }),
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://gateway.test/") };

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("otlp/v1/logs", UriKind.Relative));
        using var response = client.Send(request);

        Assert.Equal("t1", seen);
    }

    // --- update agent -----------------------------------------------------------------

    [Fact]
    public async Task AReleaseNotSignedByThePinnedPublisher_IsNotEvenDownloaded()
    {
        using var impostor = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var downloads = 0;
        var agent = Agent(_ => { downloads++; return new HttpResponseMessage(HttpStatusCode.OK); }, healthy: true);
        var sha = new string('a', 64);

        var status = await agent.ApplyAsync(new Release("6.0.0", new Uri("https://cdn.test/6.0.0.zip"), sha, ReleaseSignature.Sign(impostor, "6.0.0", sha)));

        Assert.Equal((UpdateStatus.Failed, 0), (status, downloads));
        Assert.Equal("Failed", await RecordedStatusAsync("6.0.0"));
    }

    [Fact]
    public async Task APackageTamperedInTransit_FailsTheChecksum()
    {
        var (_, sha) = Package();
        var tampered = Package("different bytes").Bytes;
        var agent = Agent(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tampered) }, healthy: true);

        var status = await agent.ApplyAsync(Signed("6.0.1", sha));

        Assert.Equal(UpdateStatus.Failed, status);
        Assert.False(File.Exists(Path.Combine(_root, "updates", "current")));
    }

    [Fact]
    public async Task AStagedBuildThatFailsItsHealthCheck_IsRolledBack_AndTheSnapshotIsKept()
    {
        var (bytes, sha) = Package();
        var agent = Agent(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }, healthy: false);

        var status = await agent.ApplyAsync(Signed("6.0.2", sha));

        Assert.Equal(UpdateStatus.RolledBack, status);
        Assert.False(File.Exists(Path.Combine(_root, "updates", "current")));     // the running install is untouched
        Assert.False(Directory.Exists(Path.Combine(_root, "updates", "staged", "6.0.2")));
        var snapshot = Assert.Single(Directory.GetFiles(Path.Combine(_root, "updates", "snapshots")));
        AssertEncryptedCopy(snapshot);
    }

    [Fact]
    public async Task AHealthyStagedBuild_IsActivatedForTheNextRestart()
    {
        var (bytes, sha) = Package();
        var agent = Agent(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }, healthy: true);

        var status = await agent.ApplyAsync(Signed("6.0.3", sha));

        Assert.Equal(UpdateStatus.Staged, status);
        var staged = await File.ReadAllTextAsync(Path.Combine(_root, "updates", "current"));
        Assert.True(File.Exists(Path.Combine(staged, "RetailFlow.StoreEdge.dll")));
        Assert.Equal("Staged", await RecordedStatusAsync("6.0.3"));
    }

    // --- check-in --------------------------------------------------------------------

    [Theory]
    [InlineData(3, true)]   // 03:00, store closed: the update is applied
    [InlineData(14, false)] // 14:00, selling: it waits for the window
    public async Task CheckIn_ReportsTheEdge_AndAppliesTheTargetOnlyInTheMaintenanceWindow(int hour, bool applied)
    {
        _clock.Set(new DateTimeOffset(2026, 11, 15, hour, 0, 0, TimeSpan.Zero));
        await EnrolledAsync();
        var (bytes, sha) = Package();
        var target = Signed("7.0.0", sha);
        JsonElement? report = null;
        var factory = new Factory(request => request.RequestUri!.AbsolutePath switch
        {
            var p when p.EndsWith("check-in", StringComparison.Ordinal) => Report(request, out report, Json(HttpStatusCode.OK, new { target, certificateStage = "Valid" })),
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) },
        });
        var updates = new UpdateAgent(_db, factory, new FixedHealth(true), Settings(), _clock);
        var agent = new FleetAgent(new EdgeIdentity(_db, _clock), updates, new TestCertificate(), new FiscalSettings(), factory, new FleetSettings(), _clock, NullLogger<FleetAgent>.Instance);

        var answer = await agent.CheckInOnceAsync();

        Assert.Equal("7.0.0", answer!.Target!.Version);
        Assert.Equal(FleetAgent.RunningVersion, report!.Value.GetProperty("version").GetString());
        Assert.Equal(applied ? UpdateStatus.Staged : UpdateStatus.Idle, updates.Status);
    }

    [Fact]
    public async Task CheckIn_CarriesTheStoresHealth()
    {
        await EnrolledAsync();
        JsonElement? report = null;
        var factory = new Factory(request => Report(request, out report, Json(HttpStatusCode.OK, new { certificateStage = "Valid" })));
        var health = new EdgeHealth(2, 7, _clock.GetUtcNow().AddMinutes(-12), 40, 1.8, 3, _clock.GetUtcNow().AddMinutes(-4));
        var agent = new FleetAgent(new EdgeIdentity(_db, _clock), new UpdateAgent(_db, factory, new FixedHealth(true), Settings(), _clock),
            new TestCertificate(), new FiscalSettings(), factory, new FleetSettings(), _clock, NullLogger<FleetAgent>.Instance, new FixedEdgeHealth(health));

        await agent.CheckInOnceAsync();

        var sent = report!.Value.GetProperty("health");
        Assert.Equal((2, 7L, 1.8, 3), (sent.GetProperty("level").GetInt32(), sent.GetProperty("outboxPending").GetInt64(),
            sent.GetProperty("saleCloseP95Seconds").GetDouble(), sent.GetProperty("contingencyLastHour").GetInt32()));
    }

    [Fact]
    public void RecentSales_KeepsTheLastHour_AndItsP95()
    {
        using var recent = new RetailFlow.StoreEdge.Telemetry.RecentSales(_clock, listen: false);
        for (var i = 1; i <= 20; i++) recent.Closed(TimeSpan.FromSeconds(i / 10.0), i == 20 ? "contingency" : "normal");

        // 20 closes of 0.1 s to 2.0 s: the 19th is the slowest 5% boundary.
        Assert.Equal((20, 1.9, 1), recent.LastHour());

        _clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal((0, (double?)null, 0), recent.LastHour());
    }

    [Fact]
    public void RecentSales_HearsTheSameHistogramTheOperatorsDashboardsDo()
    {
        using var recent = new RetailFlow.StoreEdge.Telemetry.RecentSales(_clock);
        RetailFlow.Telemetry.BusinessMetrics.SaleClosed(TimeSpan.FromMilliseconds(700), "contingency");
        var (sales, _, contingency) = recent.LastHour();
        Assert.True(sales >= 1 && contingency >= 1); // other tests may close sales in parallel; this one is in there
    }

    private sealed class FixedEdgeHealth(EdgeHealth health) : IEdgeHealthSource
    {
        public Task<EdgeHealth> ReadAsync(CancellationToken cancellationToken = default) => Task.FromResult(health);
    }

    [Fact]
    public async Task ANotYetEnrolledEdge_DoesNotCheckIn()
    {
        var calls = 0;
        var factory = new Factory(_ => { calls++; return new HttpResponseMessage(HttpStatusCode.OK); });
        var agent = new FleetAgent(new EdgeIdentity(_db, _clock), new UpdateAgent(_db, factory, new FixedHealth(true), Settings(), _clock),
            new TestCertificate(), new FiscalSettings(), factory, new FleetSettings(), _clock, NullLogger<FleetAgent>.Instance);

        Assert.Null(await agent.CheckInOnceAsync());
        Assert.Equal(0, calls);
    }

    // --- helpers -----------------------------------------------------------------------

    private async Task<EdgeIdentity> EnrolledAsync()
    {
        var identity = new EdgeIdentity(_db, _clock);
        using var gateway = Client(_ => Json(HttpStatusCode.Created, new { deviceId = Device, storeId = Store }));
        await identity.EnrollAsync(gateway, "token");
        return identity;
    }

    private UpdateSettings Settings() => new()
    {
        PublisherPublicKey = Convert.ToBase64String(_publisher.ExportSubjectPublicKeyInfo()),
        Root = Path.Combine(_root, "updates"),
    };

    private UpdateAgent Agent(Func<HttpRequestMessage, HttpResponseMessage> cdn, bool healthy) =>
        new(_db, new Factory(cdn), new FixedHealth(healthy), Settings(), _clock);

    private Release Signed(string version, string sha) =>
        new(version, new Uri($"https://cdn.test/{version}.zip"), sha, ReleaseSignature.Sign(_publisher, version, sha));

    private static (byte[] Bytes, string Sha) Package(string content = "build")
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var writer = new StreamWriter(zip.CreateEntry("RetailFlow.StoreEdge.dll").Open());
            writer.Write(content);
        }

        var bytes = memory.ToArray();
        return (bytes, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private void AssertEncryptedCopy(string snapshot)
    {
        using (var withKey = new SqliteConnection(_db.ConnectionStringFor(snapshot)))
        {
            withKey.Open();
            using var command = withKey.CreateCommand();
            command.CommandText = "SELECT count(*) FROM device_updates";
            Assert.IsType<long>(command.ExecuteScalar());
        }

        using var withoutKey = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = snapshot, Pooling = false }.ToString());
        withoutKey.Open();
        using var probe = withoutKey.CreateCommand();
        probe.CommandText = "SELECT count(*) FROM sqlite_master";
        Assert.Throws<SqliteException>(() => probe.ExecuteScalar()); // the snapshot is as unreadable as the original
    }

    private async Task<string?> RecordedStatusAsync(string version)
    {
        await using var connection = await _db.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT status FROM device_updates WHERE version = $v";
        command.Parameters.AddWithValue("$v", version);
        return (string?)await command.ExecuteScalarAsync();
    }

    private static HttpResponseMessage Report(HttpRequestMessage request, out JsonElement? body, HttpResponseMessage response)
    {
        body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result).RootElement;
        return response;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };

    private static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new Stub(respond)) { BaseAddress = new Uri("http://gateway.test/") };

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => Client(respond);
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    private sealed class FixedHealth(bool passes) : IStagedHealthCheck
    {
        public Task<bool> PassesAsync(string stagedFolder, CancellationToken cancellationToken) => Task.FromResult(passes);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

        public void Advance(TimeSpan by) => _now += by;

        public void Set(DateTimeOffset to) => _now = to;
    }
}
