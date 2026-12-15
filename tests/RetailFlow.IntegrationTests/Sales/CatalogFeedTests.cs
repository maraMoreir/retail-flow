using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Contracts.Catalog;
using Wolverine;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>
/// ERP Connector → RabbitMQ → Api → store feed: an event published on the integration
/// exchange lands in the catalog replica and comes out of the edge feed, in the shape the
/// Store Edge applies.
/// </summary>
[Collection(nameof(SaleApiGroup))]
public sealed class CatalogFeedTests(SaleApiFixture api)
{
    private static HttpRequestMessage Feed(string? since = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/edge/v1/catalog" + (since is null ? string.Empty : $"?since={since}"), UriKind.Relative));
        request.Headers.Add("X-RetailFlow-Contract", "1");
        return request;
    }

    private static async Task<JsonElement?> PollAsync(HttpClient client, Func<JsonElement, bool> until)
    {
        for (var i = 0; i < 40; i++)
        {
            var response = await client.SendAsync(Feed());
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
                if (until(body)) return body;
            }

            await Task.Delay(250);
        }

        return null;
    }

    [Fact]
    public async Task ACatalogChange_ReachesTheStoreFeed_ThroughTheBroker()
    {
        using var client = api.Client();
        var code = "IT-" + Guid.NewGuid().ToString("N")[..8];
        using var scope = api.Services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();

        var change = new CatalogChangedV1(Guid.CreateVersion7(), Guid.Parse("0196a1d4-0000-7000-8000-000000000001"), "SAP",
            [new CatalogChangedV1.Product(Guid.CreateVersion7(), code, "PRODUTO TESTE", null, "09012100", null, "UN",
                new CatalogChangedV1.Tax(0, "5102", "Taxed", 18m, 0m, 0m, "Standard"))],
            [new CatalogChangedV1.Price($"SAP:{code}:1", code, 9.90m, DateTimeOffset.UtcNow.AddMinutes(-1), null)]);
        await bus.PublishAsync(change);

        var feed = await PollAsync(client, f => f.GetProperty("products").EnumerateArray().Any(p => p.GetProperty("code").GetString() == code));

        Assert.True(feed is not null, await DiagnoseAsync(code, change));
        var product = feed!.Value.GetProperty("products").EnumerateArray().Single(p => p.GetProperty("code").GetString() == code);
        Assert.Equal("Taxed", product.GetProperty("tax").GetProperty("icms").GetString());
        Assert.Contains(feed.Value.GetProperty("priceRules").EnumerateArray(), r => r.GetProperty("product").GetString() == code && r.GetProperty("price").GetDecimal() == 9.90m);

        // Nothing newer than the watermark: the store gets 204, not the same delta again.
        var again = await client.SendAsync(Feed(feed.Value.GetProperty("watermark").GetString()));
        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);
    }

    /// <summary>
    /// A price the ERP no longer has leaves the stores: the snapshot's list decides, so a
    /// rule it names that has not arrived yet survives, whatever the order of the events.
    /// </summary>
    [Fact]
    public async Task APriceMissingFromTheSnapshot_IsRemovedFromTheStores_WhateverTheEventOrder()
    {
        using var client = api.Client();
        var tenant = Guid.Parse("0196a1d4-0000-7000-8000-000000000001");
        var code = "IT-" + Guid.NewGuid().ToString("N")[..8];
        var (kept, ended, late) = ($"SAP:{code}:kept", $"SAP:{code}:ended", $"SAP:{code}:late");
        using var scope = api.Services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        CatalogChangedV1 Prices(params string[] ids) => new(Guid.CreateVersion7(), tenant, "SAP", [],
            [.. ids.Select(id => new CatalogChangedV1.Price(id, code, 9.90m, DateTimeOffset.UtcNow.AddMinutes(-1), null))]);

        await bus.InvokeAsync(Prices(kept, ended));
        await bus.InvokeAsync(new PriceSnapshotCompletedV1(Guid.CreateVersion7(), tenant, "SAP", [kept, late])); // before "late" lands
        await bus.InvokeAsync(Prices(late));

        Assert.Equal(1, await api.CountAsync($"select count(*) from store_catalog.price_rules where id = '{ended}' and not active"));
        Assert.Equal(2, await api.CountAsync($"select count(*) from store_catalog.price_rules where id in ('{kept}', '{late}') and active"));

        var feed = await PollAsync(client, f => f.GetProperty("removedPriceRules").EnumerateArray().Any(r => r.GetString() == ended));
        Assert.True(feed is not null, "the ended price never reached the stores as removed");
    }

    /// <summary>
    /// ADR-0030, "mensagem fora de ordem": two readings of the same product and price,
    /// delivered newest first. The replica keeps the newest reading; the late, older one
    /// changes nothing - not the description, not the price, not the feed.
    /// </summary>
    [Fact]
    public async Task AnOlderReadingArrivingLate_DoesNotOverwriteTheNewer()
    {
        var tenant = Guid.Parse("0196a1d4-0000-7000-8000-000000000001");
        var code = "IT-" + Guid.NewGuid().ToString("N")[..8];
        var product = Guid.CreateVersion7();
        var read = DateTimeOffset.UtcNow;
        using var scope = api.Services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        CatalogChangedV1 Reading(string description, decimal price, DateTimeOffset at) => new(Guid.CreateVersion7(), tenant, "SAP",
            [new CatalogChangedV1.Product(product, code, description, null, "09012100", null, "UN", null)],
            [new CatalogChangedV1.Price($"SAP:{code}:1", code, price, read.AddDays(-1), null)], at);

        await bus.InvokeAsync(Reading("NOVA DESCRICAO", 12.50m, read));
        var seq = await api.CountAsync($"select change_seq from store_catalog.products where code = '{code}'");
        await bus.InvokeAsync(Reading("DESCRICAO ANTIGA", 9.90m, read.AddMinutes(-5)));

        Assert.Equal(1, await api.CountAsync($"select count(*) from store_catalog.products where code = '{code}' and description = 'NOVA DESCRICAO'"));
        Assert.Equal(1, await api.CountAsync($"select count(*) from store_catalog.price_rules where product_code = '{code}' and price = 12.50"));
        Assert.Equal(seq, await api.CountAsync($"select change_seq from store_catalog.products where code = '{code}'")); // nothing re-sent to the stores

        await bus.InvokeAsync(Reading("MAIS NOVA", 13.00m, read.AddMinutes(1))); // and a newer one still lands
        Assert.Equal(1, await api.CountAsync($"select count(*) from store_catalog.price_rules where product_code = '{code}' and price = 13.00"));
    }

    [Fact]
    public async Task AFullErpPage_GoesInByCopy_TheSameEventTwiceChangesNothing_AndACodeTwiceKeepsTheLast()
    {
        var tenant = Guid.Parse("0196a1d4-0000-7000-8000-000000000001");
        var prefix = "CP-" + Guid.NewGuid().ToString("N")[..6] + "-";
        var read = DateTimeOffset.UtcNow;
        var tax = new CatalogChangedV1.Tax(0, "5102", "00", 18m, 2m, 0m, "01");
        var products = Enumerable.Range(0, 500).Select(i => new CatalogChangedV1.Product(
            Guid.CreateVersion7(), prefix + i, "PRODUTO " + i, i % 2 == 0 ? null : "789" + i.ToString("D10", System.Globalization.CultureInfo.InvariantCulture),
            "09012100", null, "UN", i % 3 == 0 ? null : tax)).ToList();
        products.Add(products[7] with { Description = "PRODUTO 7 CORRIGIDO" }); // the same code later in the page: the last one counts
        var prices = products.Take(500).Select((p, i) => new CatalogChangedV1.Price($"SAP:{p.Code}:1", p.Code, 10m + i / 100m, read.AddDays(-1), i % 4 == 0 ? read.AddDays(30) : null)).ToList();
        var page = new CatalogChangedV1(Guid.CreateVersion7(), tenant, "SAP", products, prices, read);
        using var scope = api.Services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();

        await bus.InvokeAsync(page);

        Assert.Equal(500, await api.CountAsync($"select count(*) from store_catalog.products where code like '{prefix}%'"));
        Assert.Equal(500, await api.CountAsync($"select count(*) from store_catalog.price_rules where product_code like '{prefix}%'"));
        Assert.Equal(1, await api.CountAsync($"select count(*) from store_catalog.products where code = '{prefix}7' and description = 'PRODUTO 7 CORRIGIDO'"));
        Assert.Equal(333, await api.CountAsync($"select count(*) from store_catalog.products where code like '{prefix}%' and tax->>'cfop' = '5102'"));
        Assert.Equal(125, await api.CountAsync($"select count(*) from store_catalog.price_rules where product_code like '{prefix}%' and valid_to is not null"));
        Assert.Equal(1, await api.CountAsync($"select count(*) from store_catalog.price_rules where product_code = '{prefix}499' and price = 14.99"));

        var seq = await api.CountAsync($"select max(change_seq) from store_catalog.products where code like '{prefix}%'");
        await bus.InvokeAsync(page with { EventId = Guid.CreateVersion7() }); // redelivered: no store downloads it again
        Assert.Equal(seq, await api.CountAsync($"select max(change_seq) from store_catalog.products where code like '{prefix}%'"));
        Assert.Equal(500, await api.CountAsync($"select count(distinct change_seq) from store_catalog.products where code like '{prefix}%'"));
    }

    /// <summary>Where the event stopped, when it did not reach the feed.</summary>
    private async Task<string> DiagnoseAsync(string code, CatalogChangedV1 change)
    {
        string inline;
        try
        {
            using var scope = api.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(change);
            inline = "inline invoke ok";
        }
        catch (Exception ex)
        {
            inline = "inline invoke threw " + ex.GetType().Name + ": " + ex.Message;
        }

        async Task<string> Q(string sql)
        {
            try
            {
                return (await api.CountAsync(sql)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (Npgsql.PostgresException ex)
            {
                return ex.MessageText;
            }
        }

        var deadLetter = string.Empty;
        try
        {
            await using var connection = new Npgsql.NpgsqlConnection(api.PostgresConnectionString);
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand("select message_type || ': ' || coalesce(exception_type, '') || ' ' || coalesce(exception_message, '') from wolverine.wolverine_dead_letters order by id desc limit 3", connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) deadLetter += reader.GetString(0) + " | ";
        }
        catch (Npgsql.PostgresException ex)
        {
            deadLetter = ex.MessageText;
        }

        var onExchange = (await api.DrainEventsAsync(TimeSpan.Zero)).Count(e => e.Contains(code, StringComparison.Ordinal));
        string queue;
        try
        {
            var q = await api.Probe.QueueDeclarePassiveAsync("api.events");
            queue = $"api.events messages={q.MessageCount} consumers={q.ConsumerCount}";
        }
        catch (RabbitMQ.Client.Exceptions.OperationInterruptedException ex)
        {
            queue = "api.events: " + ex.Message;
        }

        var dlq = "dlq: none";
        try
        {
            if (await api.Probe.BasicGetAsync("wolverine-dead-letter-queue", autoAck: false) is { } dead)
            {
                var headers = dead.BasicProperties.Headers ?? new Dictionary<string, object?>();
                dlq = "dlq: " + string.Join(", ", headers.Select(h => h.Key + "=" + (h.Value is byte[] b ? System.Text.Encoding.UTF8.GetString(b) : h.Value)));
            }
        }
        catch (RabbitMQ.Client.Exceptions.OperationInterruptedException ex)
        {
            dlq = "dlq: " + ex.Message;
        }

        return $"{inline}; on the exchange (probe queue): {onExchange}; {queue}; {dlq}; replica rows for {code}: {await Q($"select count(*) from store_catalog.products where code = '{code}'")}; " +
               $"outgoing envelopes: {await Q("select count(*) from wolverine.wolverine_outgoing_envelopes")}; " +
               $"incoming envelopes: {await Q("select count(*) from wolverine.wolverine_incoming_envelopes")}; " +
               $"dead letters: {await Q("select count(*) from wolverine.wolverine_dead_letters")} [{deadLetter}]";
    }
}
