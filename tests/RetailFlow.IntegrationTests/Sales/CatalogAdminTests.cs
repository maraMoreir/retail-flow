using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Contracts.Catalog;
using Wolverine;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>
/// The Admin's catalog: filtered per column and paged in the database, so the screen never
/// receives more than one page.
/// </summary>
[Collection(nameof(SaleApiGroup))]
public sealed class CatalogAdminTests(SaleApiFixture api)
{
    private static readonly Guid Tenant = Guid.Parse("0196a1d4-0000-7000-8000-000000000001");
    private static readonly CatalogChangedV1.Tax Taxed = new(0, "5102", "Taxed", 18m, 0m, 0m, "Standard");

    private HttpClient Admin()
    {
        var client = api.Client();
        client.DefaultRequestHeaders.Add("X-Test-Roles", "admin");
        return client;
    }

    private static async Task<JsonElement> PageAsync(HttpClient admin, string query)
    {
        var response = await admin.GetAsync(new Uri($"/admin/v1/catalog/products?{query}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    /// <summary>Three products under one fresh prefix: sellable, without price, without NCM.</summary>
    private async Task<string> SeedAsync(HttpClient admin)
    {
        var prefix = "ADM" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant();
        using var scope = api.Services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        var since = DateTimeOffset.UtcNow.AddMinutes(-1);
        await bus.PublishAsync(new CatalogChangedV1(Guid.CreateVersion7(), Tenant, "SAP",
            [
                new(Guid.CreateVersion7(), $"{prefix}-A", "AMENDOIM TORRADO", "7891000100103", "20081100", null, "KG", Taxed),
                new(Guid.CreateVersion7(), $"{prefix}-B", "BISCOITO 50%", null, "19053100", null, "UN", Taxed),
                new(Guid.CreateVersion7(), $"{prefix}-C", "CAFE MOIDO", null, null, null, "UN", null),
            ],
            [
                new($"SAP:{prefix}-A:1", $"{prefix}-A", 9.90m, since, null),
                new($"SAP:{prefix}-C:1", $"{prefix}-C", 50.00m, since, null),
            ]));

        for (var i = 0; i < 40; i++)
        {
            var page = await PageAsync(admin, $"product={prefix}&pageSize=10");
            if (page.GetProperty("matching").GetInt32() == 3
                && page.GetProperty("products").EnumerateArray().Count(p => p.GetProperty("price").ValueKind == JsonValueKind.Number) == 2)
            {
                return prefix;
            }

            await Task.Delay(250);
        }

        throw new TimeoutException($"The products {prefix}-A/B/C never reached the catalog replica.");
    }

    private static string[] Codes(JsonElement page) =>
        [.. page.GetProperty("products").EnumerateArray().Select(p => p.GetProperty("code").GetString()!)];

    [Fact]
    public async Task ThePage_IsCutInTheDatabase_AndCountsWhatTheFiltersLetThrough()
    {
        using var admin = Admin();
        var prefix = await SeedAsync(admin);

        var second = await PageAsync(admin, $"product={prefix}&pageSize=2&page=2");

        Assert.Equal(3, second.GetProperty("matching").GetInt32());
        Assert.Equal(2, second.GetProperty("page").GetInt32());
        Assert.Equal([$"{prefix}-C"], Codes(second)); // ordered by description: AMENDOIM, BISCOITO | CAFE
        Assert.True(second.GetProperty("total").GetInt32() >= 3); // the whole catalog, not the filtered part

        // A page past the end is the last page, not an empty one.
        Assert.Equal(2, (await PageAsync(admin, $"product={prefix}&pageSize=2&page=9")).GetProperty("page").GetInt32());
    }

    [Fact]
    public async Task EachColumn_FiltersOnItsOwn_AndTheyCombine()
    {
        using var admin = Admin();
        var prefix = await SeedAsync(admin);

        Assert.Equal([$"{prefix}-A"], Codes(await PageAsync(admin, $"product={prefix}&gtin=7891000100103")));
        Assert.Equal([$"{prefix}-A"], Codes(await PageAsync(admin, $"product={prefix}&unit=kg")));
        Assert.Equal([$"{prefix}-B"], Codes(await PageAsync(admin, $"product={prefix}&ncm=1905")));
        Assert.Equal([$"{prefix}-C"], Codes(await PageAsync(admin, $"product={prefix}&priceMin=20")));
        Assert.Equal([$"{prefix}-A"], Codes(await PageAsync(admin, $"product={prefix}&priceMin=5&priceMax=10")));
        Assert.Equal([$"{prefix}-A", $"{prefix}-B"], Codes(await PageAsync(admin, $"product={prefix}&unit=&ncm=0")));
    }

    [Fact]
    public async Task TheSituationFilter_MatchesTheTagTheAdminShows()
    {
        using var admin = Admin();
        var prefix = await SeedAsync(admin);

        Assert.Equal([$"{prefix}-A"], Codes(await PageAsync(admin, $"product={prefix}&situation=sellable")));
        Assert.Equal([$"{prefix}-B"], Codes(await PageAsync(admin, $"product={prefix}&situation=no-price")));
        Assert.Equal([$"{prefix}-C"], Codes(await PageAsync(admin, $"product={prefix}&situation=no-tax")));

        var unknown = await admin.GetAsync(new Uri("/admin/v1/catalog/products?situation=whatever", UriKind.Relative));
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
    }

    [Fact]
    public async Task APercentSign_IsSearchedLiterally_NotAsAWildcard()
    {
        using var admin = Admin();
        var prefix = await SeedAsync(admin);

        var page = await PageAsync(admin, $"product={Uri.EscapeDataString("%")}&pageSize=100");

        // As a wildcard it would match the whole catalog; taken literally, only "BISCOITO 50%".
        Assert.Contains($"{prefix}-B", Codes(page));
        Assert.All(page.GetProperty("products").EnumerateArray(), p => Assert.Contains('%', p.GetProperty("description").GetString()!));
    }
}
