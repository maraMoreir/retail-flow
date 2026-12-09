using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RetailFlow.Api.Stores;
using RetailFlow.DeviceManagement.Enrollment;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>The store registry through the Admin API: what makes a store valid, and the pilot ring following the store.</summary>
[Collection(nameof(SaleApiGroup))]
public sealed class StoreRegistryTests(SaleApiFixture api)
{
    private const string ValidCnpj = "12345678000195";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private HttpClient Admin()
    {
        var client = api.Client();
        client.DefaultRequestHeaders.Add("X-Test-Roles", "admin");
        return client;
    }

    private static object Store(string code, bool pilot = false, string document = ValidCnpj, string dayStart = "06:00") =>
        new { code, name = "Loja " + code, document, stateCode = "SP", timeZone = "America/Sao_Paulo", dayStart, active = true, pilot };

    private static string Code() => "T" + Random.Shared.Next(100_000, 999_999);

    private static async Task<JsonElement> DeviceAsync(HttpClient admin, Guid device) =>
        (await admin.GetFromJsonAsync<JsonElement>("/admin/v1/devices", Web)).EnumerateArray().Single(d => d.GetProperty("id").GetGuid() == device);

    [Fact]
    public async Task APilotStore_PutsItsEdgesInThePilotRing_AndUnmarkingItMovesThemOut()
    {
        using var admin = Admin();
        var store = Guid.CreateVersion7();
        var code = Code();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/admin/v1/stores/{store}", Store(code, pilot: true))).StatusCode);

        // A device enrolled afterwards starts in the pilot ring, without claiming it.
        var token = (await (await admin.PostAsync(new Uri($"/admin/v1/stores/{store}/enrollment-tokens", UriKind.Relative), null))
            .Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("token").GetString()!;
        using var anonymous = api.Client();
        anonymous.DefaultRequestHeaders.Authorization = null;
        using var key = DeviceProof.NewKey();
        var enrolled = await anonymous.PostAsJsonAsync("/device/v1/enroll", new { token, publicKey = DeviceProof.PublicKeyOf(key) });
        var device = (await enrolled.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("deviceId").GetGuid();
        Assert.Equal("Pilot", (await DeviceAsync(admin, device)).GetProperty("ring").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/admin/v1/stores/{store}", Store(code, pilot: false))).StatusCode);
        Assert.NotEqual("Pilot", (await DeviceAsync(admin, device)).GetProperty("ring").GetString());

        var listed = (await admin.GetFromJsonAsync<JsonElement>("/admin/v1/stores", Web)).GetProperty("stores").EnumerateArray()
            .Single(s => s.GetProperty("id").GetGuid() == store);
        Assert.Equal(("06:00", 1), (listed.GetProperty("dayStart").GetString(), listed.GetProperty("devices").GetInt32()));
    }

    [Fact]
    public async Task AStoreCode_BelongsToOneStore()
    {
        using var admin = Admin();
        var code = Code();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/admin/v1/stores/{Guid.CreateVersion7()}", Store(code))).StatusCode);

        var second = await admin.PutAsJsonAsync($"/admin/v1/stores/{Guid.CreateVersion7()}", Store(code));
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("stores.code_taken", (await second.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("title").GetString());
    }

    [Fact]
    public async Task AnInvalidStore_IsRefusedWithTheReason()
    {
        using var admin = Admin();
        var refused = await admin.PutAsJsonAsync($"/admin/v1/stores/{Guid.CreateVersion7()}", Store(Code(), document: "11111111111111"));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("stores.invalid_cnpj", (await refused.Content.ReadFromJsonAsync<JsonElement>(Web)).GetProperty("title").GetString());
    }
}

/// <summary>What a store registration must carry, without the database.</summary>
public sealed class StoreRulesTests
{
    private static StoreRequest Valid() => new("001", "Loja Centro", "12.345.678/0001-95", "sp", "America/Sao_Paulo", "06:00");

    [Fact]
    public void AValidStore_IsNormalised()
    {
        var (store, problem) = StoreRules.Check(Guid.CreateVersion7(), Valid());
        Assert.Null(problem);
        Assert.Equal(("12345678000195", "SP", new TimeOnly(6, 0)), (store!.Document, store.StateCode, store.DayStart));
    }

    [Theory]
    [InlineData("12345678000195", true)]
    [InlineData("11222333000181", true)]
    [InlineData("12345678000196", false)] // wrong check digit
    [InlineData("11111111111111", false)] // all equal
    [InlineData("1234567800019", false)]
    public void TheCnpj_ChecksItsDigits(string cnpj, bool valid) => Assert.Equal(valid, StoreRules.IsCnpj(cnpj));

    [Theory]
    [InlineData("XX", null, null, "stores.invalid_state")]
    [InlineData(null, "Mars/Olympus", null, "stores.invalid_time_zone")]
    [InlineData(null, null, "13:00", "stores.invalid_day_start")] // a whole morning would land in "yesterday"
    [InlineData(null, null, "6h", "stores.invalid_day_start")]
    public void WhatWouldMoveSalesBetweenDays_IsRefused(string? state, string? zone, string? dayStart, string expected)
    {
        var body = Valid() with { StateCode = state ?? "SP", TimeZone = zone ?? "America/Sao_Paulo", DayStart = dayStart ?? "06:00" };
        Assert.Equal(expected, StoreRules.Check(Guid.CreateVersion7(), body).Problem);
    }
}
