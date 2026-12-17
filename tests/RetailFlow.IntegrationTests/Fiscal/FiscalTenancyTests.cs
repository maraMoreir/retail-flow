extern alias fiscalhost;

using System.Net;
using System.Net.Http.Json;

namespace RetailFlow.IntegrationTests.Fiscal;

/// <summary>ADR-0014: Fiscal takes the tenant from the token, and refuses one it does not serve before touching the database.</summary>
public sealed class FiscalTenancyTests(FiscalHostFixture host) : IClassFixture<FiscalHostFixture>
{
    [Fact]
    public async Task TheBackOffice_OfAnotherTenant_IsRefused()
    {
        using var ours = host.AdminClientOf(FiscalHostFixture.Tenant, "admin");
        using var unnamed = host.AdminClient("admin"); // a single-tenant deployment reads "no claim" as its own chain
        using var theirs = host.AdminClientOf(Guid.CreateVersion7(), "admin");

        Assert.Equal(HttpStatusCode.OK, (await ours.GetAsync("/fiscal/admin/v1/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await unnamed.GetAsync("/fiscal/admin/v1/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await theirs.GetAsync("/fiscal/admin/v1/documents")).StatusCode);
    }

    [Fact]
    public async Task ADevice_OfAnotherTenant_LeasesNothing()
    {
        var device = Guid.CreateVersion7();
        using var stranger = host.DeviceClient(device, Guid.CreateVersion7(), tenant: Guid.CreateVersion7());
        var request = new { deviceId = device, cnpj = "12345678000195", model = 65, series = 42, size = 10 };

        using var answer = await stranger.PostAsJsonAsync("/fiscal/v1/number-ranges/lease", request);

        Assert.Equal(HttpStatusCode.Forbidden, answer.StatusCode);
    }
}
