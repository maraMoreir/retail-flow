using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using RetailFlow.Api.Operators;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>
/// ADR-0038: Keycloak says who may work a till, the back office sets the till PIN, and the
/// store downloads a roster it can check offline - with the PIN's hash, never the PIN.
/// </summary>
[Collection(nameof(SaleApiGroup))]
public sealed class OperatorRosterTests(SaleApiFixture api)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task TheBackOfficeSetsThePin_AndTheStoreGetsOnlyWhoCanSignIn_WithTheHash()
    {
        var ana = new OperatorRecord(Guid.NewGuid(), "ana", "Ana Lima", "1001", ["operator"]);
        var bia = new OperatorRecord(Guid.NewGuid(), "bia", "Bia Reis", "9001", ["operator", "manager"]);
        var caio = new OperatorRecord(Guid.NewGuid(), "caio", "Caio Souza", null, ["operator"]);
        api.Operators.People.AddRange([ana, bia, caio]);
        using var admin = api.Client();
        admin.DefaultRequestHeaders.Add("X-Test-Roles", "admin");
        using var store = api.Client();
        store.DefaultRequestHeaders.Add("X-RetailFlow-Contract", "1");

        var weak = await admin.PutAsJsonAsync(new Uri($"/admin/v1/operators/{ana.Id}/pin", UriKind.Relative), new { pin = "1234" });
        var noMatricula = await admin.PutAsJsonAsync(new Uri($"/admin/v1/operators/{caio.Id}/pin", UriKind.Relative), new { pin = "2580" });
        var forAna = await admin.PutAsJsonAsync(new Uri($"/admin/v1/operators/{ana.Id}/pin", UriKind.Relative), new { pin = "2580" });
        var forBia = await admin.PutAsJsonAsync(new Uri($"/admin/v1/operators/{bia.Id}/pin", UriKind.Relative), new { pin = "73195" });
        var listed = await admin.GetFromJsonAsync<List<Listed>>(new Uri("/admin/v1/operators", UriKind.Relative), Web);
        var roster = await store.GetFromJsonAsync<List<Roster>>(new Uri("/edge/v1/operators", UriKind.Relative), Web);

        Assert.Equal((HttpStatusCode.BadRequest, HttpStatusCode.Conflict), (weak.StatusCode, noMatricula.StatusCode));
        Assert.Equal((HttpStatusCode.NoContent, HttpStatusCode.NoContent), (forAna.StatusCode, forBia.StatusCode));
        Assert.Equal([true, true, false], new[] { ana, bia, caio }.Select(p => listed!.Single(l => l.Id == p.Id).HasPin));
        Assert.Equal(["1001", "9001"], roster!.Where(r => r.Id == ana.Id || r.Id == bia.Id).Select(r => r.Matricula).Order());
        Assert.DoesNotContain(roster!, r => r.Id == caio.Id);
        var anaEntry = roster!.Single(r => r.Id == ana.Id);
        Assert.True(OperatorPin.Verify("2580", anaEntry.PinHash));
        Assert.False(OperatorPin.Verify("0000", anaEntry.PinHash));
        Assert.Contains("manager", roster!.Single(r => r.Id == bia.Id).Roles);
        Assert.Equal(0, await api.CountAsync("select count(*) from shared.operator_pins where pin_hash like '%2580%'"));
    }

    private sealed record Listed(Guid Id, bool HasPin);

    private sealed record Roster(Guid Id, string Matricula, IReadOnlyList<string> Roles, string PinHash);
}
