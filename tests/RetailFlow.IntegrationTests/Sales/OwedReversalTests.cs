using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using RetailFlow.DeviceManagement.Enrollment;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>
/// ADR-0016's exception queue: a card charge the store could not give back reaches the back
/// office through the check-in, leaves it when the store refunds it, and - once the back
/// office concludes it - the store is told to stop retrying, so nobody is refunded twice.
/// </summary>
[Collection(nameof(SaleApiGroup))]
public sealed class OwedReversalTests(SaleApiFixture api)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private HttpClient Admin()
    {
        var client = api.Client();
        client.DefaultRequestHeaders.Add("X-Test-Roles", "admin");
        return client;
    }

    private async Task<(HttpClient Device, Guid Id)> EnrolledDeviceAsync()
    {
        using var admin = Admin();
        var issued = await admin.PostAsync(new Uri($"/admin/v1/stores/{SaleApiFixture.StoreId}/enrollment-tokens", UriKind.Relative), null);
        var token = (await issued.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("token").GetString()!;

        var device = api.Client();
        device.DefaultRequestHeaders.Authorization = null;
        using var key = DeviceProof.NewKey();
        var enrolled = await device.PostAsJsonAsync("/device/v1/enroll", new { token, publicKey = DeviceProof.PublicKeyOf(key) });
        var id = (await enrolled.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("deviceId").GetGuid();
        var now = DateTimeOffset.UtcNow;
        var proved = await device.PostAsJsonAsync("/device/v1/token",
            new { deviceId = id, at = now.ToUnixTimeSeconds(), nonce = "owed-1", signature = DeviceProof.Sign(key, id, now, "owed-1") });
        var access = (await proved.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("accessToken").GetString()!;
        device.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", access);
        device.DefaultRequestHeaders.Add("X-RetailFlow-Contract", "1");
        return (device, id);
    }

    private static object Owed(string concentratorId) => new
    {
        concentratorId, acquirerNsu = "NSU-" + concentratorId, authorizationCode = "AUTH1", method = "credit", amount = 18.90m,
        authorizedAt = DateTimeOffset.UtcNow.AddHours(-1), problem = "acquirer refused the refund",
    };

    private static async Task<JsonElement> CheckInAsync(HttpClient device, object[]? owed)
    {
        var response = await device.PostAsJsonAsync("/edge/v1/check-in", new { version = "5.3.0", contract = 1, updateStatus = "Idle", owedReversals = owed });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Web);
    }

    private async Task<List<JsonElement>> QueueAsync(Guid device)
    {
        using var admin = Admin();
        var owed = await admin.GetFromJsonAsync<JsonElement>("/admin/v1/reversals/owed", Web);
        return [.. owed.EnumerateArray().Where(o => o.GetProperty("deviceId").GetGuid() == device)];
    }

    [Fact]
    public async Task AChargeTheStoreCouldNotGiveBack_IsQueuedWithADeadline_AndLeavesWhenTheStoreRefundsIt()
    {
        var (device, id) = await EnrolledDeviceAsync();
        using var _ = device;

        await CheckInAsync(device, [Owed("TX-A"), Owed("TX-B")]);
        var queued = await QueueAsync(id);
        Assert.Equal(["TX-A", "TX-B"], queued.Select(o => o.GetProperty("concentratorId").GetString()).Order());
        var a = queued.Single(o => o.GetProperty("concentratorId").GetString() == "TX-A");
        Assert.Equal(TimeSpan.FromDays(2), a.GetProperty("dueAt").GetDateTimeOffset() - a.GetProperty("firstReportedAt").GetDateTimeOffset());

        await CheckInAsync(device, [Owed("TX-B")]); // the store's own retry gave TX-A back
        Assert.Equal(["TX-B"], (await QueueAsync(id)).Select(o => o.GetProperty("concentratorId").GetString()));

        await CheckInAsync(device, null); // an Edge that does not send the list: nothing is taken as refunded
        Assert.Single(await QueueAsync(id));
    }

    [Fact]
    public async Task OnceTheBackOfficeConcludesIt_TheStoreIsToldToStopRetrying()
    {
        var (device, id) = await EnrolledDeviceAsync();
        using var _ = device;
        await CheckInAsync(device, [Owed("TX-C")]);

        using var admin = Admin();
        var noReason = await admin.PostAsJsonAsync($"/admin/v1/reversals/{id}/TX-C/resolve", new { resolution = " " });
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        var resolved = await admin.PostAsJsonAsync($"/admin/v1/reversals/{id}/TX-C/resolve",
            new { resolution = "Estornado pelo portal da adquirente", onBehalfOf = "Ana (financeiro)" });
        Assert.Equal(HttpStatusCode.NoContent, resolved.StatusCode);
        Assert.Empty(await QueueAsync(id));

        var answer = await CheckInAsync(device, [Owed("TX-C")]); // the store still has it as owed
        Assert.Equal(["TX-C"], answer.GetProperty("stopReversals").EnumerateArray().Select(x => x.GetString()));

        var again = await admin.PostAsJsonAsync($"/admin/v1/reversals/{id}/TX-C/resolve", new { resolution = "de novo" });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }
}
