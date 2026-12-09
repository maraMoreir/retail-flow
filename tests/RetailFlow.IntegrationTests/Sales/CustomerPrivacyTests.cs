using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Contracts.Customers;
using RetailFlow.Customers.Persistence;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>
/// ADR-0027 end to end on a real Postgres: the ERP's customers land in the replica as
/// fingerprints, a till finds one by CPF, every access is on the record, and an erasure
/// removes the operational copy, keeps what the law keeps, and is not undone by the next sync.
/// </summary>
[Collection(nameof(SaleApiGroup))]
public sealed class CustomerPrivacyTests(SaleApiFixture api)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Card(Guid CustomerId, string Code, string Name);

    private sealed record Retained(string Category, string LegalReference);

    private sealed record Answer(bool FoundInReplica, List<string> Erased, List<Retained> Retained);

    private sealed record Access(string Actor, Guid? StoreId, string Purpose, bool Found);

    private static HttpRequestMessage Post(string url, object body, bool edge = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(url, UriKind.Relative)) { Content = JsonContent.Create(body) };
        if (edge) request.Headers.Add("X-RetailFlow-Contract", "1");
        return request;
    }

    [Fact]
    public async Task ACustomer_IsFoundByCpf_Audited_AndErasedForGood()
    {
        var cpf = RandomCpf();
        var tenant = Guid.Parse(api.Services.GetRequiredService<IConfiguration>()["Tenancy:TenantId"]!);
        var change = new CustomersChangedV1(Guid.CreateVersion7(), tenant, "sap",
            [new(Guid.CreateVersion7(), "1000042", cpf, "ANA PEREIRA"), new(Guid.CreateVersion7(), "1000043", "12345678900", "CPF INVALIDO")]);
        var store = api.Services.GetRequiredService<CustomerStore>();
        Assert.Equal(1, await store.ApplyAsync(change)); // the invalid CPF could never be looked up: skipped

        using var edge = api.Client();
        var found = await edge.SendAsync(Post("/edge/v1/customers/lookup", new { document = Punctuated(cpf) }, edge: true));
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        Assert.Equal("ANA PEREIRA", (await found.Content.ReadFromJsonAsync<Card>(Web))!.Name);

        // Nowhere in the schema is the CPF itself - only its keyed fingerprint.
        Assert.Equal(0, await api.CountAsync(
            "select (select count(*) from customers.customers c where c::text like '%' || @cpf || '%')" +
            " + (select count(*) from customers.access_log a where a::text like '%' || @cpf || '%')", ("cpf", cpf)));

        using var admin = api.Client();
        admin.DefaultRequestHeaders.Add("X-Test-Roles", "admin");
        var erased = await admin.SendAsync(Post("/admin/v1/customers/erasures", new { document = cpf }));
        Assert.Equal(HttpStatusCode.OK, erased.StatusCode);
        var answer = (await erased.Content.ReadFromJsonAsync<Answer>(Web))!;
        Assert.True(answer.FoundInReplica);
        Assert.Equal(["customer_replica", "store_cache"], answer.Erased);
        Assert.Contains(answer.Retained, r => r.Category == "fiscal_document" && r.LegalReference.Contains("5172", StringComparison.Ordinal));

        // The ERP still has the customer and sends it again: the erasure holds.
        Assert.Equal(0, await store.ApplyAsync(change with { EventId = Guid.CreateVersion7() }));
        var gone = await edge.SendAsync(Post("/edge/v1/customers/lookup", new { document = cpf }, edge: true));
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);

        var log = await admin.SendAsync(Post("/admin/v1/customers/accesses", new { document = cpf }));
        var accesses = (await log.Content.ReadFromJsonAsync<List<Access>>(Web))!;
        Assert.Contains(accesses, a => a is { Purpose: "sale_identification", Found: true, Actor: "user:edge-device" } && a.StoreId == SaleApiFixture.StoreId);
        Assert.Contains(accesses, a => a is { Purpose: "sale_identification", Found: false });
        Assert.Contains(accesses, a => a.Purpose == "erasure");
    }

    [Fact]
    public async Task WhatIsNotACpf_IsRefused_BeforeAnythingIsLookedUp()
    {
        using var edge = api.Client();

        var response = await edge.SendAsync(Post("/edge/v1/customers/lookup", new { document = "123" }, edge: true));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static string Punctuated(string cpf) => $"{cpf[..3]}.{cpf[3..6]}.{cpf[6..9]}-{cpf[9..]}";

    private static string RandomCpf()
    {
        var digits = Enumerable.Range(0, 9).Select(_ => Random.Shared.Next(10)).ToList();
        for (var length = 9; length <= 10; length++)
        {
            var sum = 0;
            for (var i = 0; i < length; i++) sum += digits[i] * (length + 1 - i);
            var remainder = sum % 11;
            digits.Add(remainder < 2 ? 0 : 11 - remainder);
        }

        return string.Concat(digits);
    }
}
