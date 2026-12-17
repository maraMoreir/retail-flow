extern alias fiscalhost;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using RetailFlow.Fiscal.Archive;
using RetailFlow.Fiscal.Nfce;
using RetailFlow.Fiscal.Sefaz;
using RetailFlow.Fiscal.Signing;
using RetailFlow.SharedKernel.Identity;
using fiscalhost::RetailFlow.Fiscal.Host;

namespace RetailFlow.IntegrationTests.Fiscal;

/// <summary>
/// Phase 11 (ADR-0006): the back office fixes fiscal documents by hand - previews the DANFE
/// from the archived XML, cancels inside the state's window, inutilises numbers never used.
/// Each goes signed with the vault's A1 and is archived with SEFAZ's protocol; what SEFAZ
/// refuses, or what the rules forbid, leaves the index as it was.
/// </summary>
public sealed class FiscalAdminTests(FiscalHostFixture host) : IClassFixture<FiscalHostFixture>
{
    private static long _number = 7000;
    private static readonly TenantId Tenant = TenantId.From(FiscalHostFixture.Tenant);

    /// <summary>The store's NFC-e, archived the way the Cloud Sync Worker sends it; returns its index id.</summary>
    private async Task<(Guid Id, AccessKey Key)> ArchivedNfceAsync()
    {
        var (key, xml) = FiscalSamples.SignedNfce(host.Vault.A1, Interlocked.Increment(ref _number));
        using (var device = host.DeviceClient(Guid.CreateVersion7(), Guid.CreateVersion7()))
        {
            var upload = new NfceUpload(Guid.Empty, key.Value, Guid.CreateVersion7(), FiscalSamples.SoldAt, "135260000000001", xml);
            using var response = await device.PostAsJsonAsync("/fiscal/v1/documents", upload with { StoreId = StoreOf(device) });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await using var command = host.Db.CreateCommand("select id from fiscal.documents where tenant_id = @t and access_key = @k");
        command.Parameters.AddWithValue("t", Tenant.Value);
        command.Parameters.AddWithValue("k", key.Value);
        return ((Guid)(await command.ExecuteScalarAsync())!, key);
    }

    private static Guid StoreOf(HttpClient device)
    {
        var token = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(device.DefaultRequestHeaders.Authorization!.Parameter);
        return Guid.Parse(token.GetClaim(DeviceAuthentication.StoreClaim).Value);
    }

    /// <summary>The service on the host's stores and archive, with this test's clock and SEFAZ.</summary>
    private FiscalAdministration Administration(DateTimeOffset now, ScriptedSefaz sefaz) => new(
        host.Services.GetRequiredService<FiscalAdminStore>(), host.Services.GetRequiredService<IXmlArchive>(), host.Vault, sefaz,
        new ReturnNfeOptions(), new FiscalAdminOptions { NfceCancellationMinutes = { ["SP"] = 30 } },
        new FakeTimeProvider(now), NullLogger<FiscalAdministration>.Instance);

    private async Task<string> StatusAsync(Guid id)
    {
        await using var command = host.Db.CreateCommand("select status from fiscal.documents where tenant_id = @t and id = @id");
        command.Parameters.AddWithValue("t", Tenant.Value);
        command.Parameters.AddWithValue("id", id);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task TheFiscalScreens_AreForAdminsOnly()
    {
        using var anonymous = host.Client();
        using var customer = host.AdminClient("customer");
        using var admin = host.AdminClient("admin");

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/fiscal/admin/v1/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await customer.GetAsync("/fiscal/admin/v1/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/fiscal/admin/v1/documents")).StatusCode);

        // A store's device token, good for archiving, is not an admin.
        using var device = host.DeviceClient(Guid.CreateVersion7(), Guid.CreateVersion7());
        Assert.NotEqual(HttpStatusCode.OK, (await device.GetAsync("/fiscal/admin/v1/documents")).StatusCode);
    }

    [Fact]
    public async Task TheDanfe_IsReadFromTheArchivedXml_AndSaysWhenTheWindowClosed()
    {
        var (id, key) = await ArchivedNfceAsync();
        using var admin = host.AdminClient("admin");

        using var list = JsonDocument.Parse(await admin.GetStringAsync($"/fiscal/admin/v1/documents?search={key.Value[^12..]}"));
        Assert.Equal(id, list.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid());

        using var detail = JsonDocument.Parse(await admin.GetStringAsync($"/fiscal/admin/v1/documents/{id}"));
        var danfe = detail.RootElement.GetProperty("danfe");
        Assert.Equal(key.Value, danfe.GetProperty("accessKey").GetString());
        Assert.Equal(65, danfe.GetProperty("model").GetInt32());
        Assert.Equal("CAFE 500G", danfe.GetProperty("items")[0].GetProperty("description").GetString());
        Assert.Equal(19.80m, danfe.GetProperty("totals").GetProperty("total").GetDecimal());
        Assert.Equal("Dinheiro", danfe.GetProperty("payments")[0].GetProperty("description").GetString());

        // Sold on 15/11 at 10:30: 30 minutes in SP, long gone by the real clock.
        Assert.Equal(FiscalSamples.SoldAt.AddMinutes(30), detail.RootElement.GetProperty("cancellableUntil").GetDateTimeOffset());
        Assert.Contains("prazo de cancelamento terminou", detail.RootElement.GetProperty("cannotCancel").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task InsideTheWindow_ACancellation_IsSignedSentArchived_AndRecorded()
    {
        var (id, key) = await ArchivedNfceAsync();
        var sefaz = new ScriptedSefaz();
        var fiscal = Administration(FiscalSamples.SoldAt.AddMinutes(12), sefaz);

        var result = await fiscal.CancelAsync(Tenant, id, "Cliente desistiu da compra no caixa", "backoffice.test");

        Assert.Equal(AdminVerdict.Done, result.Verdict);
        Assert.Equal("135260000077777", result.Protocol);
        Assert.Equal(65, sefaz.LastModel); // the NFC-e web service, not the NF-e one

        var sent = XDocument.Parse(Assert.Single(sefaz.Events));
        Assert.True(NfeSigner.Verify(sent));
        Assert.Equal(key.Value, (string)sent.Descendants(NfceXmlBuilder.Ns + "chNFe").Single());
        Assert.Equal("135260000000001", (string)sent.Descendants(NfceXmlBuilder.Ns + "nProt").Single());

        Assert.Equal("cancelled", await StatusAsync(id));
        var detail = await fiscal.DetailAsync(Tenant, id);
        Assert.Equal("135260000077777", detail!.Document.CancelProtocol);
        Assert.Equal("Esta nota já está cancelada.", detail.CannotCancel);

        // The event and SEFAZ's answer, archived next to the document.
        await using var command = host.Db.CreateCommand("select cancel_xml_uri from fiscal.documents where tenant_id = @t and id = @id");
        command.Parameters.AddWithValue("t", Tenant.Value);
        command.Parameters.AddWithValue("id", id);
        var uri = (string)(await command.ExecuteScalarAsync())!;
        Assert.EndsWith($"{key.Value}-110111-01.xml", uri, StringComparison.Ordinal);
        var proc = XDocument.Parse((await host.Services.GetRequiredService<IXmlArchive>().ReadAsync(uri))!);
        Assert.Equal("procEventoNFe", proc.Root!.Name.LocalName);
        Assert.Single(proc.Root.Elements(NfceXmlBuilder.Ns + "retEvento"));

        // Twice is refused before SEFAZ is asked again.
        Assert.Equal(AdminVerdict.Refused, (await fiscal.CancelAsync(Tenant, id, "Cliente desistiu da compra no caixa", "backoffice.test")).Verdict);
        Assert.Single(sefaz.Events);
    }

    [Fact]
    public async Task CancellingASalesNfce_TellsTheApiThroughTheOutbox_ThatTheSaleStillCounts()
    {
        var (id, key) = await ArchivedNfceAsync();
        Guid sale;
        await using (var reference = host.Db.CreateCommand("select reference_id from fiscal.documents where tenant_id = @t and id = @id"))
        {
            reference.Parameters.AddWithValue("t", Tenant.Value);
            reference.Parameters.AddWithValue("id", id);
            sale = (Guid)(await reference.ExecuteScalarAsync())!;
        }

        var factory = new RabbitMQ.Client.ConnectionFactory { Uri = new Uri(host.RabbitMqUri) };
        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        var probe = (await channel.QueueDeclareAsync(string.Empty, durable: false, exclusive: true, autoDelete: true)).QueueName;
        await channel.ExchangeDeclareAsync("retailflow.integration-events", "fanout", durable: true, autoDelete: false);
        await channel.QueueBindAsync(probe, "retailflow.integration-events", string.Empty);

        var result = await Administration(FiscalSamples.SoldAt.AddMinutes(12), new ScriptedSefaz()).CancelAsync(Tenant, id, "Valor digitado errado no caixa", "backoffice.test");
        Assert.Equal(AdminVerdict.Done, result.Verdict);

        JsonElement? published = null;
        for (var i = 0; i < 40 && published is null; i++)
        {
            var message = await channel.BasicGetAsync(probe, autoAck: true);
            if (message is null)
            {
                await Task.Delay(250);
                continue;
            }

            var body = JsonDocument.Parse(message.Body).RootElement.Clone();
            if (body.TryGetProperty("accessKey", out var k) && k.GetString() == key.Value) published = body;
        }

        Assert.NotNull(published);
        Assert.Equal((sale, Tenant.Value, "backoffice.test"),
            (published.Value.GetProperty("saleId").GetGuid(), published.Value.GetProperty("tenantId").GetGuid(), published.Value.GetProperty("cancelledBy").GetString()));
    }

    [Fact]
    public async Task WhatTheRulesOrSefazRefuse_LeavesTheDocumentAuthorised()
    {
        var (id, _) = await ArchivedNfceAsync();
        var sefaz = new ScriptedSefaz { EventAnswer = new SefazAnswer(true, 501, "Rejeicao: Prazo de cancelamento superior ao previsto na Legislacao") };

        // Too short a reason, and past the window: refused here, SEFAZ never asked.
        Assert.Equal(AdminVerdict.Refused, (await Administration(FiscalSamples.SoldAt.AddMinutes(5), sefaz).CancelAsync(Tenant, id, "erro", "x")).Verdict);
        Assert.Equal(AdminVerdict.Refused, (await Administration(FiscalSamples.SoldAt.AddMinutes(31), sefaz).CancelAsync(Tenant, id, "Cliente desistiu da compra no caixa", "x")).Verdict);
        Assert.Empty(sefaz.Events);

        // Over HTTP the real clock is past the window too: a 409 that says why.
        using var admin = host.AdminClient("admin");
        using var late = await admin.PostAsJsonAsync($"/fiscal/admin/v1/documents/{id}/cancellation", new { reason = "Cliente desistiu da compra no caixa" });
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);

        // SEFAZ says no: nothing changes.
        var rejected = await Administration(FiscalSamples.SoldAt.AddMinutes(5), sefaz).CancelAsync(Tenant, id, "Cliente desistiu da compra no caixa", "x");
        Assert.Equal(AdminVerdict.Rejected, rejected.Verdict);
        Assert.StartsWith("501", rejected.Detail, StringComparison.Ordinal);
        Assert.Equal("authorized", await StatusAsync(id));
    }

    [Fact]
    public async Task Inutilization_OfNumbersNeverUsed_IsRecorded_AndOfUsedOnes_Refused()
    {
        var (_, used) = await ArchivedNfceAsync();
        using var admin = host.AdminClient("admin");
        var free = Interlocked.Add(ref _number, 10) + 100;

        using var ok = await admin.PostAsJsonAsync("/fiscal/admin/v1/inutilizations", new
        {
            cnpj = FiscalSamples.Cnpj, state = "SP", model = 65, series = 1, first = free, last = free + 2,
            reason = "Numeros pulados por falha no PDV da loja",
        });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var sent = XDocument.Parse(host.Sefaz.Inutilizations.Last());
        Assert.True(NfeSigner.Verify(sent));
        Assert.Equal(free.ToString(System.Globalization.CultureInfo.InvariantCulture), (string)sent.Descendants(NfceXmlBuilder.Ns + "nNFIni").Single());

        using var list = JsonDocument.Parse(await admin.GetStringAsync("/fiscal/admin/v1/inutilizations"));
        var recorded = list.RootElement.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("first").GetInt64() == free);
        Assert.Equal("135260000088888", recorded.GetProperty("protocol").GetString());
        Assert.Equal("backoffice.test", recorded.GetProperty("requestedBy").GetString());

        var before = host.Sefaz.Inutilizations.Count;
        using var refused = await admin.PostAsJsonAsync("/fiscal/admin/v1/inutilizations", new
        {
            cnpj = FiscalSamples.Cnpj, state = "SP", model = 65, series = 1, first = used.Number - 1, last = used.Number + 1,
            reason = "Numeros pulados por falha no PDV da loja",
        });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains(used.Number.ToString(System.Globalization.CultureInfo.InvariantCulture), await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(before, host.Sefaz.Inutilizations.Count);
    }
}
