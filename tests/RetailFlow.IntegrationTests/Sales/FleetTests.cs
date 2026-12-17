using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using RetailFlow.DeviceManagement.Enrollment;
using RetailFlow.DeviceManagement.Fleet;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>A Store Edge's life in the cloud, end to end: enroll, prove, check in, get revoked.</summary>
[Collection(nameof(SaleApiGroup))]
public sealed class FleetTests(SaleApiFixture api)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private HttpClient Admin()
    {
        var client = api.Client();
        client.DefaultRequestHeaders.Add("X-Test-Roles", "admin");
        return client;
    }

    private async Task<string> EnrollmentTokenAsync()
    {
        using var admin = Admin();
        var response = await admin.PostAsync(new Uri($"/admin/v1/stores/{SaleApiFixture.StoreId}/enrollment-tokens", UriKind.Relative), null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("token").GetString()!;
    }

    private static async Task<Guid> EnrollAsync(HttpClient anonymous, string token, ECDsa key)
    {
        var enrolled = await anonymous.PostAsJsonAsync("/device/v1/enroll", new { token, publicKey = DeviceProof.PublicKeyOf(key) });
        Assert.Equal(HttpStatusCode.Created, enrolled.StatusCode);
        return (await enrolled.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("deviceId").GetGuid();
    }

    private static Task<HttpResponseMessage> AccessTokenAsync(HttpClient anonymous, Guid device, ECDsa key, string nonce, DateTimeOffset? at = null)
    {
        var when = at ?? DateTimeOffset.UtcNow;
        return anonymous.PostAsJsonAsync("/device/v1/token", new { deviceId = device, at = when.ToUnixTimeSeconds(), nonce, signature = DeviceProof.Sign(key, device, when, nonce) });
    }

    private static HttpRequestMessage AsDevice(HttpRequestMessage request, string accessToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add("X-RetailFlow-Contract", "1");
        return request;
    }

    private static HttpRequestMessage CheckIn(string accessToken, DateTimeOffset certificateExpiry) => AsDevice(
        new HttpRequestMessage(HttpMethod.Post, new Uri("/edge/v1/check-in", UriKind.Relative))
        {
            Content = JsonContent.Create(new { version = "5.3.0", contract = 1, updateStatus = "Idle", certificate = new { thumbprint = "ABC123", notAfter = certificateExpiry } }),
        },
        accessToken);

    [Fact]
    public async Task ADevice_EnrollsOnce_ProvesItsKey_ChecksIn_AndStopsWhenRevoked()
    {
        using var anonymous = api.Client();
        anonymous.DefaultRequestHeaders.Authorization = null;
        using var key = DeviceProof.NewKey();
        var token = await EnrollmentTokenAsync();

        var device = await EnrollAsync(anonymous, token, key);

        // The token is burnt: a second machine cannot enroll with it.
        using var other = DeviceProof.NewKey();
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.PostAsJsonAsync("/device/v1/enroll", new { token, publicKey = DeviceProof.PublicKeyOf(other) })).StatusCode);

        // Proof of possession → short-lived token; the same nonce twice is a replay.
        var issued = await AccessTokenAsync(anonymous, device, key, "n-1");
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var accessToken = (await issued.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("accessToken").GetString()!;
        Assert.Equal(HttpStatusCode.Unauthorized, (await AccessTokenAsync(anonymous, device, key, "n-1")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AccessTokenAsync(anonymous, device, other, "n-2")).StatusCode); // someone else's key

        // Check-in with the device token: the A1 expiring in 20 days is escalated.
        var checkedIn = await anonymous.SendAsync(CheckIn(accessToken, DateTimeOffset.UtcNow.AddDays(20)));
        Assert.Equal(HttpStatusCode.OK, checkedIn.StatusCode);
        Assert.Equal(nameof(CertificateStage.Distribute), (await checkedIn.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("certificateStage").GetString());

        using (var admin = Admin())
        {
            var inventory = await admin.GetFromJsonAsync<JsonElement>("/admin/v1/devices", Web);
            var row = inventory.EnumerateArray().Single(d => d.GetProperty("id").GetGuid() == device);
            Assert.Equal(("5.3.0", "ABC123"), (row.GetProperty("version").GetString(), row.GetProperty("certificateThumbprint").GetString()));

            Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync(new Uri($"/admin/v1/devices/{device}/revoke", UriKind.Relative), null)).StatusCode);
        }

        // Revoked: no new token, and the still-valid one stops at the next check-in and sync.
        Assert.Equal(HttpStatusCode.Forbidden, (await AccessTokenAsync(anonymous, device, key, "n-3")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.SendAsync(CheckIn(accessToken, DateTimeOffset.UtcNow.AddDays(20)))).StatusCode);
        var sync = AsDevice(new HttpRequestMessage(HttpMethod.Post, new Uri("/edge/v1/sync", UriKind.Relative)) { Content = JsonContent.Create(Array.Empty<object>()) }, accessToken);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.SendAsync(sync)).StatusCode);
    }

    [Fact]
    public async Task TheHealthAnEdgeReports_ShowsUpInTheNetworkHealth()
    {
        using var anonymous = api.Client();
        anonymous.DefaultRequestHeaders.Authorization = null;
        using var key = DeviceProof.NewKey();
        var device = await EnrollAsync(anonymous, await EnrollmentTokenAsync(), key);
        var accessToken = (await (await AccessTokenAsync(anonymous, device, key, "h-1")).Content.ReadFromJsonAsync<JsonElement>(Web))
            .GetProperty("accessToken").GetString()!;

        var oldest = DateTimeOffset.UtcNow.AddMinutes(-25);
        var checkIn = AsDevice(new HttpRequestMessage(HttpMethod.Post, new Uri("/edge/v1/check-in", UriKind.Relative))
        {
            Content = JsonContent.Create(new
            {
                version = "5.3.0", contract = 1, updateStatus = "Idle",
                health = new { level = 2, outboxPending = 12, oldestPendingAt = oldest, salesLastHour = 80, saleCloseP95Seconds = 2.4, contingencyLastHour = 9, priceAppliedAt = DateTimeOffset.UtcNow },
            }),
        }, accessToken);
        Assert.Equal(HttpStatusCode.OK, (await anonymous.SendAsync(checkIn)).StatusCode);

        using var admin = Admin();
        var stores = await admin.GetFromJsonAsync<JsonElement>("/admin/v1/network-health", Web);
        var reported = stores.EnumerateArray().SelectMany(st => st.GetProperty("devices").EnumerateArray())
            .Single(d => d.GetProperty("deviceId").GetGuid() == device).GetProperty("health");
        Assert.Equal((2, 12L, 2.4, 9), (reported.GetProperty("level").GetInt32(), reported.GetProperty("outboxPending").GetInt64(),
            reported.GetProperty("saleCloseP95Seconds").GetDouble(), reported.GetProperty("contingencyLastHour").GetInt32()));
    }

    [Fact]
    public async Task ARollout_IsNotPromotedBeforeItsRingsDwell()
    {
        using var admin = Admin();
        var version = "9." + Random.Shared.Next(1000, 9999) + ".0";
        using var publisher = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var sha = new string('a', 64);

        var started = await admin.PostAsJsonAsync("/admin/v1/rollouts", new Release(version, new Uri("https://cdn.test/edge.zip"), sha, ReleaseSignature.Sign(publisher, version, sha)));
        var promoted = await admin.PostAsync(new Uri($"/admin/v1/rollouts/{version}/promote", UriKind.Relative), null);

        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, promoted.StatusCode);
        Assert.Contains("day", await promoted.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyAdmins_IssueEnrollmentTokens()
    {
        using var client = api.Client(); // a till, not an admin

        var response = await client.PostAsync(new Uri($"/admin/v1/stores/{SaleApiFixture.StoreId}/enrollment-tokens", UriKind.Relative), null);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
