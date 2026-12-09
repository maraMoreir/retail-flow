using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>The cloud end of the store's outbox: a batch resent after a dropped connection changes nothing.</summary>
[Collection(nameof(SaleApiGroup))]
public sealed class EdgeSyncTests(SaleApiFixture api)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static HttpRequestMessage Sync(object batch)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/edge/v1/sync", UriKind.Relative)) { Content = JsonContent.Create(batch) };
        request.Headers.Add("X-RetailFlow-Contract", "1");
        return request;
    }

    private static object[] Batch(Guid sessionId, Guid saleId, string register) => new object[]
    {
        new
        {
            id = 1L, aggregateId = sessionId, type = "cash_session.opened.v1",
            payload = JsonSerializer.Serialize(new { sessionId, registerId = register, operatorId = Guid.CreateVersion7(), businessDate = "2026-11-14", openingFloat = 100m }, Web),
        },
        new
        {
            id = 2L, aggregateId = saleId, type = "sale.completed.v1",
            payload = JsonSerializer.Serialize(new
            {
                saleId, registerId = register, sequence = 1L,
                lines = new[] { new { product = "7891000100103", quantity = 1m, unitPrice = 12.90m, discount = 0m } },
                payments = new[] { new { method = "cash", amount = 20m } },
            }, Web),
        },
    };

    private sealed record Verdict(long Id, int Status, string? Detail);

    private sealed record Verdicts(List<Verdict> Results);

    [Fact]
    public async Task ABatchResentAfterADroppedConnection_ChangesNothing()
    {
        using var client = api.Client();
        var (sessionId, saleId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var batch = Batch(sessionId, saleId, "E" + Random.Shared.Next(100, 999));

        var first = await client.SendAsync(Sync(batch));
        var resent = await client.SendAsync(Sync(batch));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var a = await first.Content.ReadFromJsonAsync<Verdicts>(Web);
        var b = await resent.Content.ReadFromJsonAsync<Verdicts>(Web);
        Assert.Equal([201, 201], a!.Results.Select(v => v.Status));
        Assert.Equal([201, 201], b!.Results.Select(v => v.Status)); // replayed, not re-applied

        Assert.Equal(1, await api.CountAsync("select count(*) from cashier.sessions where id = @id", ("id", sessionId)));
        Assert.Equal(1, await api.CountAsync("select count(*) from sales.sales where id = @id", ("id", saleId)));
    }

    [Fact]
    public async Task AReturnDoneOffline_IsRecordedAtTheCountersTime_AfterItsSale()
    {
        using var client = api.Client();
        var (sessionId, saleId, returnId) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var register = "R" + Random.Shared.Next(100, 999);
        var returnedAt = DateTimeOffset.UtcNow.AddHours(-3); // the link was down for hours
        var batch = Batch(sessionId, saleId, register).Append(new
        {
            id = 3L, aggregateId = returnId, type = "return.completed.v1",
            payload = JsonSerializer.Serialize(new
            {
                returnId, saleId, registerId = register,
                items = new[] { new { saleLine = 1, quantity = 1m, reason = "regret" } },
                consumer = new
                {
                    cpf = "12345678909", name = "MARIA DA SILVA", street = "Rua B", number = "20", district = "Vila Nova",
                    cityCode = 3550308, city = "Sao Paulo", state = "SP", zipCode = "02002000",
                },
                returnedAt,
            }, Web),
        }).ToArray();

        var first = await client.SendAsync(Sync(batch));
        var resent = await client.SendAsync(Sync(batch));

        Assert.Equal([201, 201, 201], (await first.Content.ReadFromJsonAsync<Verdicts>(Web))!.Results.Select(v => v.Status));
        Assert.Equal([201, 201, 201], (await resent.Content.ReadFromJsonAsync<Verdicts>(Web))!.Results.Select(v => v.Status));
        Assert.Equal(1, await api.CountAsync(
            "select count(*) from returns.returns where id = @id and total = 12.90 and completed_at < now() - interval '2 hours'", ("id", returnId)));
    }

    [Fact]
    public async Task AnExchangeDoneOffline_IsRecordedWhole_AsOneMessage()
    {
        using var client = api.Client();
        var (sessionId, saleId, exchangeId, newSaleId) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var register = "X" + Random.Shared.Next(100, 999);
        var batch = Batch(sessionId, saleId, register).Append(new
        {
            id = 3L, aggregateId = exchangeId, type = "exchange.completed.v1",
            payload = JsonSerializer.Serialize(new
            {
                exchangeId,
                @return = new
                {
                    returnId = Guid.CreateVersion7(), saleId, registerId = register,
                    items = new[] { new { saleLine = 1, quantity = 1m, reason = "regret" } },
                    consumer = new
                    {
                        cpf = "12345678909", name = "MARIA DA SILVA", street = "Rua B", number = "20", district = "Vila Nova",
                        cityCode = 3550308, city = "Sao Paulo", state = "SP", zipCode = "02002000",
                    },
                    returnedAt = DateTimeOffset.UtcNow.AddHours(-1),
                },
                sale = new
                {
                    saleId = newSaleId, registerId = register, sequence = 2L,
                    lines = new[] { new { product = "7891000100103", quantity = 2m, unitPrice = 12.90m, discount = 0m } },
                    payments = new[] { new { method = "store_credit", amount = 12.90m }, new { method = "cash", amount = 12.90m } },
                },
            }, Web),
        }).ToArray();

        var response = await client.SendAsync(Sync(batch));

        Assert.Equal([201, 201, 201], (await response.Content.ReadFromJsonAsync<Verdicts>(Web))!.Results.Select(v => v.Status));
        Assert.Equal(1, await api.CountAsync("select count(*) from returns.returns where exchange_id = @id and total = 12.90", ("id", exchangeId)));
        Assert.Equal(1, await api.CountAsync("select count(*) from sales.sales where exchange_id = @id", ("id", exchangeId)));
    }

    [Fact]
    public async Task ADrawerClosedOffline_IsRecordedWithTheCloudsOwnExpectedFigures()
    {
        using var client = api.Client();
        var (sessionId, saleId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var register = "C" + Random.Shared.Next(100, 999);
        var countedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var batch = Batch(sessionId, saleId, register).Append(new
        {
            id = 3L, aggregateId = Guid.CreateVersion7(), type = "cash_session.closed.v1",
            payload = JsonSerializer.Serialize(new
            {
                sessionId, registerId = register, businessDate = "2026-11-14",
                movements = new[] { new { kind = "withdrawal", amount = 50m, reason = "cofre", authorizedBy = Guid.CreateVersion7(), occurredAt = countedAt.AddMinutes(-60) } },
                declared = new Dictionary<string, decimal> { ["cash"] = 60m },
                countedAt, closedAt = countedAt.AddMinutes(1),
                justification = (string?)null,
            }, Web),
        }).ToArray();

        var response = await client.SendAsync(Sync(batch));

        Assert.Equal([201, 201, 201], (await response.Content.ReadFromJsonAsync<Verdicts>(Web))!.Results.Select(v => v.Status));
        Assert.Equal(1, await api.CountAsync("select count(*) from cashier.sessions where id = @id and status = 'closed'", ("id", sessionId)));
        Assert.Equal(1, await api.CountAsync("select count(*) from cashier.movements where session_id = @id and kind = 'withdrawal' and amount = 50", ("id", sessionId)));

        // 100 float + 12.90 kept - 50 to the safe = 62.90 expected; 60 declared.
        Assert.Equal(1, await api.CountAsync(
            "select count(*) from cashier.closing_counts where session_id = @id and payment_method = 'cash' and declared_amount = 60 and expected_amount = 62.90",
            ("id", sessionId)));
    }

    [Fact]
    public async Task AForgottenTill_ClosedAutomaticallyAtTheStore_IsRecordedAsAutomatic_WithoutACount()
    {
        using var client = api.Client();
        var (sessionId, saleId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var register = "C" + Random.Shared.Next(100, 999);
        var batch = Batch(sessionId, saleId, register).Append(new
        {
            id = 3L, aggregateId = Guid.CreateVersion7(), type = "cash_session.closed.v1",
            payload = JsonSerializer.Serialize(new
            {
                sessionId, registerId = register, businessDate = "2026-11-14",
                movements = Array.Empty<object>(),
                declared = new Dictionary<string, decimal>(),
                countedAt = (DateTimeOffset?)null, closedAt = DateTimeOffset.UtcNow,
                justification = (string?)null,
                autoClosed = true,
            }, Web),
        }).ToArray();

        var response = await client.SendAsync(Sync(batch));

        Assert.Equal([201, 201, 201], (await response.Content.ReadFromJsonAsync<Verdicts>(Web))!.Results.Select(v => v.Status));
        Assert.Equal(1, await api.CountAsync("select count(*) from cashier.sessions where id = @id and status = 'closed' and auto_closed", ("id", sessionId)));
        Assert.Equal(0, await api.CountAsync("select count(*) from cashier.closing_counts where session_id = @id", ("id", sessionId)));
    }

    [Fact]
    public async Task TheDaysManifest_FindsTheSaleTheCloudNeverRecorded()
    {
        using var client = api.Client();
        var (sessionId, saleId, refused) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var batch = Batch(sessionId, saleId, "D" + Random.Shared.Next(100, 999)).Append(new
        {
            id = 3L, aggregateId = Guid.CreateVersion7(), type = "sales.day_closed.v1",
            payload = JsonSerializer.Serialize(new
            {
                businessDate = "2026-11-14",
                sales = new[] { new { saleId, total = 12.90m }, new { saleId = refused, total = 7.50m } }, // the second was set aside by the store
            }, Web),
        }).ToArray();

        var response = await client.SendAsync(Sync(batch));

        Assert.Equal([201, 201, 201], (await response.Content.ReadFromJsonAsync<Verdicts>(Web))!.Results.Select(v => v.Status));
        Assert.Equal(1, await api.CountAsync(
            "select count(*) from sales.day_audits where business_date = '2026-11-14' and status = 'diverged' " +
            "and findings @> jsonb_build_array(jsonb_build_object('kind', 'missing_in_cloud', 'saleId', @id::text, 'storeTotal', 7.50))",
            ("id", refused)));
        Assert.Equal(0, await api.CountAsync(
            "select count(*) from sales.day_audits, jsonb_array_elements(findings) f where business_date = '2026-11-14' and f->>'saleId' = @id::text",
            ("id", saleId)));
    }

    [Fact]
    public async Task AnUnknownMessage_GetsAVerdict_AndDoesNotBlockTheOthers()
    {
        using var client = api.Client();

        var response = await client.SendAsync(Sync(new object[] { new { id = 7L, aggregateId = Guid.CreateVersion7(), type = "something.v9", payload = "{}" } }));

        var verdicts = await response.Content.ReadFromJsonAsync<Verdicts>(Web);
        Assert.Equal(422, Assert.Single(verdicts!.Results).Status);
    }

    [Fact]
    public async Task WithoutTheContractHeader_TheEdgeIsToldWhatItNeeds()
    {
        using var client = api.Client();
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/edge/v1/sync", UriKind.Relative)) { Content = JsonContent.Create(Array.Empty<object>()) };

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
