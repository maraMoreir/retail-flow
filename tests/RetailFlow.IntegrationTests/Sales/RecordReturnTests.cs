using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Contracts.Fiscal;
using Wolverine;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>
/// ADR-0017 end to end on real Postgres: a return is its own record, never a negative sale;
/// stock comes back to the floor or to quarantine; refunds go back to the original tenders,
/// and one the acquirer did not confirm stays visible as awaiting refund.
/// </summary>
[Collection(nameof(SaleApiGroup))]
public sealed class RecordReturnTests(SaleApiFixture api)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static int _register;

    private static string NextRegister() => $"D{Interlocked.Increment(ref _register):000}";

    /// <summary>
    /// Line 1: 2 × 9.90 = 19.80; line 2: 0.385 kg × 49.999 = 19.25. Total 39.05, paid
    /// 20.00 by debit and 50.00 cash (change 30.95, so the drawer kept 19.05 in cash).
    /// </summary>
    private async Task<(HttpClient Client, string Register, Guid SaleId)> SoldAsync()
    {
        var client = api.Client();
        var register = NextRegister();
        var opened = await client.PostIdempotentAsync("/cash-sessions", new
        {
            sessionId = Guid.CreateVersion7(),
            registerId = register,
            operatorId = Guid.CreateVersion7(),
            businessDate = "2026-11-14",
            openingFloat = 100m,
        }, Guid.CreateVersion7());
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);

        var saleId = Guid.CreateVersion7();
        var sold = await client.PostIdempotentAsync("/sales", new
        {
            saleId,
            registerId = register,
            sequence = 1,
            lines = new object[]
            {
                new { product = "7891000100103", quantity = 2m, unitPrice = 9.90m },
                new { product = "2000000004521", quantity = 0.385m, unitPrice = 49.999m },
            },
            payments = new object[]
            {
                new { method = "debit", amount = 20m, acquirerNsu = $"NSU-{saleId:N}", tefTransactionId = $"SITEF-{saleId:N}", authorizationCode = "A1B2" },
                new { method = "cash", amount = 50m },
            },
        }, Guid.CreateVersion7());
        Assert.Equal(HttpStatusCode.Created, sold.StatusCode);
        return (client, register, saleId);
    }

    private static readonly object Consumer = new
    {
        cpf = "12345678909", name = "MARIA DA SILVA", street = "Rua B", number = "20", district = "Vila Nova",
        cityCode = 3550308, city = "Sao Paulo", state = "SP", zipCode = "02002000",
    };

    private static object Return(Guid returnId, Guid saleId, string register, object[] items, object[]? refunds = null) =>
        new { returnId, saleId, registerId = register, items, refunds = refunds ?? [], consumer = Consumer };

    private Task<long> Count(string sql, Guid id) => api.CountAsync(sql, ("id", id));

    [Fact]
    public async Task APartialReturn_IsItsOwnRecord_StockComesBack_AndTheRefundGoesToTheCard()
    {
        var (client, register, saleId) = await SoldAsync();
        using var _ = client;
        var returnId = Guid.CreateVersion7();
        var key = Guid.CreateVersion7();
        var body = Return(returnId, saleId, register,
            [new { saleLine = 1, quantity = 2m, reason = "regret" }],
            [new { paymentIndex = 0, confirmed = true, acquirerNsu = $"RNSU-{returnId:N}", tefTransactionId = $"RSITEF-{returnId:N}" }]);

        var first = await client.PostIdempotentAsync("/returns", body, key);
        var replay = await client.PostIdempotentAsync("/returns", body, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        var answer = await first.Content.ReadFromJsonAsync<JsonElement>(Web);
        Assert.Equal(19.80m, answer.GetProperty("total").GetDecimal());

        Assert.Equal(1, await Count("select count(*) from returns.returns where id = @id", returnId));
        Assert.Equal(1, await Count("select count(*) from sales.sales where id = @id", saleId)); // the sale is untouched: no negative sale
        Assert.Equal(1, await Count(
            "select count(*) from stock_ledger.movements where reference_id = @id and kind = 'return' and location = 'sales_floor' and quantity = 2", returnId));
        Assert.Equal(1, await Count(
            "select count(*) from payments.transactions where return_id = @id and method = 'debit' and status = 'refunded' and amount = 19.80", returnId));
    }

    [Fact]
    public async Task ADefect_GoesToQuarantine_AndAnUnconfirmedCardRefund_StaysAwaiting()
    {
        var (client, register, saleId) = await SoldAsync();
        using var _ = client;
        var first = Guid.CreateVersion7();
        await client.PostIdempotentAsync("/returns", Return(first, saleId, register,
            [new { saleLine = 1, quantity = 2m, reason = "regret" }],
            [new { paymentIndex = 0, confirmed = true, acquirerNsu = $"RNSU-{first:N}", tefTransactionId = $"RSITEF-{first:N}" }]), Guid.CreateVersion7());

        // 19.25 back: the 0.20 left on the debit card (not confirmed this time), the rest in cash.
        var second = Guid.CreateVersion7();
        var response = await client.PostIdempotentAsync("/returns", Return(second, saleId, register,
            [new { saleLine = 2, quantity = 0.385m, reason = "defect" }]), Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(1, await Count(
            "select count(*) from stock_ledger.movements where reference_id = @id and location = 'quarantine'", second));
        Assert.Equal(1, await Count(
            "select count(*) from payments.transactions where return_id = @id and method = 'debit' and status = 'refund_failed' and amount = 0.20", second));
        Assert.Equal(1, await Count(
            "select count(*) from payments.transactions where return_id = @id and method = 'cash' and status = 'refunded' and amount = 19.05", second));
    }

    /// <summary>Fase 9: the back office sees the refund the counter left owed, and concludes it saying who and how.</summary>
    [Fact]
    public async Task AnOwedRefund_IsListedForTheBackOffice_AndConcludedOnce_WithWhoAndHow()
    {
        var (client, register, saleId) = await SoldAsync();
        using var _ = client;
        var returnId = Guid.CreateVersion7();
        Assert.Equal(HttpStatusCode.Created, (await client.PostIdempotentAsync("/returns", Return(returnId, saleId, register,
            [new { saleLine = 1, quantity = 2m, reason = "regret" }], [new { paymentIndex = 0, confirmed = false }]), Guid.CreateVersion7())).StatusCode);
        using var admin = api.Client();
        admin.DefaultRequestHeaders.Add("X-Test-Roles", "admin");

        var owed = (await admin.GetFromJsonAsync<List<OwedRefund>>(new Uri("/admin/v1/refunds/owed", UriKind.Relative), Web))!
            .Single(r => r.ReturnId == returnId);
        var noReason = await admin.PostAsJsonAsync(new Uri($"/admin/v1/refunds/{owed.TransactionId}/conclude", UriKind.Relative), new { resolution = " " });
        var concluded = await admin.PostAsJsonAsync(new Uri($"/admin/v1/refunds/{owed.TransactionId}/conclude", UriKind.Relative), new
        {
            resolution = "Estornado no portal da adquirente",
            acquirerNsu = $"PNSU-{returnId:N}",
            tefTransactionId = $"PORTAL-{returnId:N}",
        });
        var twice = await admin.PostAsJsonAsync(new Uri($"/admin/v1/refunds/{owed.TransactionId}/conclude", UriKind.Relative), new { resolution = "de novo" });

        Assert.Equal(("debit", 19.80m, saleId), (owed.Method, owed.Amount, owed.SaleId));
        Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, concluded.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
        Assert.Equal(1, await Count(
            "select count(*) from payments.transactions where return_id = @id and status = 'refunded' and resolution = 'Estornado no portal da adquirente' " +
            "and resolved_by is not null and refunded_at is not null and acquirer_nsu like 'PNSU-%'", returnId));
        Assert.DoesNotContain((await admin.GetFromJsonAsync<List<OwedRefund>>(new Uri("/admin/v1/refunds/owed", UriKind.Relative), Web))!, r => r.ReturnId == returnId);
    }

    private sealed record OwedRefund(Guid TransactionId, Guid ReturnId, Guid? SaleId, string Method, decimal Amount);

    private static readonly Guid Tenant = Guid.Parse("0196a1d4-0000-7000-8000-000000000001");

    private static NfceCancelledV1 Cancelled(Guid saleId) => new(
        Guid.CreateVersion7(), Tenant, SaleApiFixture.StoreId, saleId, new DateOnly(2026, 11, 14),
        ("3526" + saleId.ToString("N") + Guid.NewGuid().ToString("N"))[..44], DateTimeOffset.UtcNow, "fiscal@loja", "Valor digitado errado no caixa");

    private async Task<JsonElement?> PendingAsync(Guid saleId)
    {
        using var admin = api.Client();
        admin.DefaultRequestHeaders.Add("X-Test-Roles", "admin");
        var list = await admin.GetFromJsonAsync<JsonElement>("/admin/v1/sales/cancelled-receipts/", Web);
        return list.EnumerateArray().Where(c => c.GetProperty("saleId").GetGuid() == saleId).Select(c => (JsonElement?)c).SingleOrDefault();
    }

    [Fact]
    public async Task ASaleWhoseNfceWasCancelled_StaysPending_UntilEverythingSoldIsReturned()
    {
        var (client, register, saleId) = await SoldAsync();
        using var _ = client;
        using var scope = api.Services.CreateScope();
        var bus = scope.ServiceProvider.GetRequiredService<IMessageBus>();
        var cancelled = Cancelled(saleId);

        await bus.InvokeAsync(cancelled);
        await bus.InvokeAsync(cancelled with { EventId = Guid.CreateVersion7() }); // redelivered: still one

        var pending = (await PendingAsync(saleId))!.Value;
        Assert.Equal((true, 2.385m, 0m), (pending.GetProperty("saleArrived").GetBoolean(), pending.GetProperty("sold").GetDecimal(), pending.GetProperty("returned").GetDecimal()));

        var first = await client.PostIdempotentAsync("/returns", Return(Guid.CreateVersion7(), saleId, register,
            [new { saleLine = 1, quantity = 2m, reason = "regret" }]), Guid.CreateVersion7());
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(2m, (await PendingAsync(saleId))!.Value.GetProperty("returned").GetDecimal()); // part of it: still counts

        var rest = await client.PostIdempotentAsync("/returns", Return(Guid.CreateVersion7(), saleId, register,
            [new { saleLine = 2, quantity = 0.385m, reason = "regret" }]), Guid.CreateVersion7());
        Assert.Equal(HttpStatusCode.Created, rest.StatusCode);
        Assert.Null(await PendingAsync(saleId)); // all of it back: the compensation is done
    }

    [Fact]
    public async Task ACancelledNfceWhoseSaleHasNotArrived_IsPendingToo_AndConcludedOnceWithWhy()
    {
        var saleId = Guid.CreateVersion7(); // the store has not synced it yet
        using var scope = api.Services.CreateScope();
        var cancelled = Cancelled(saleId);
        await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(cancelled);

        Assert.False((await PendingAsync(saleId))!.Value.GetProperty("saleArrived").GetBoolean());

        using var admin = api.Client();
        admin.DefaultRequestHeaders.Add("X-Test-Roles", "admin");
        var url = $"/admin/v1/sales/cancelled-receipts/{cancelled.AccessKey}/conclude";
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(url, new { resolution = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(url, new { resolution = "Nova NFC-e emitida para a mesma venda", onBehalfOf = "Ana" })).StatusCode);
        Assert.Null(await PendingAsync(saleId));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(url, new { resolution = "de novo" })).StatusCode);

        await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(cancelled with { EventId = Guid.CreateVersion7() });
        Assert.Null(await PendingAsync(saleId)); // a late redelivery does not reopen it
    }

    [Fact]
    public async Task TheSameLine_CannotComeBackTwice_EvenFromTwoCountersAtOnce()
    {
        var (client, register, saleId) = await SoldAsync();
        using var _ = client;

        var attempts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            client.PostIdempotentAsync("/returns", Return(Guid.CreateVersion7(), saleId, register,
                [new { saleLine = 1, quantity = 2m, reason = "regret" }],
                [new { paymentIndex = 0, confirmed = false }]), Guid.CreateVersion7())));

        Assert.Single(attempts, r => r.StatusCode == HttpStatusCode.Created);
        var refused = Assert.Single(attempts, r => r.StatusCode != HttpStatusCode.Created);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("returns.more_than_sold", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(1, await Count("select count(*) from returns.returns where sale_id = @id", saleId));
    }

    [Fact]
    public async Task AnUnknownSale_OrReason_IsRefused()
    {
        var (client, register, saleId) = await SoldAsync();
        using var _ = client;

        var unknownSale = await client.PostIdempotentAsync("/returns", Return(Guid.CreateVersion7(), Guid.CreateVersion7(), register,
            [new { saleLine = 1, quantity = 1m, reason = "regret" }]), Guid.CreateVersion7());
        var unknownReason = await client.PostIdempotentAsync("/returns", Return(Guid.CreateVersion7(), saleId, register,
            [new { saleLine = 1, quantity = 1m, reason = "changed-my-mind" }]), Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.NotFound, unknownSale.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownReason.StatusCode);
    }

    [Fact]
    public async Task WithoutAConsumerTheNfeCanName_TheReturnIsRefused_AndTheCpfIsNotEchoed()
    {
        var (client, register, saleId) = await SoldAsync();
        using var _ = client;
        object[] items = [new { saleLine = 1, quantity = 1m, reason = "regret" }];

        var none = await client.PostIdempotentAsync("/returns",
            new { returnId = Guid.CreateVersion7(), saleId, registerId = register, items }, Guid.CreateVersion7());
        var badCpf = await client.PostIdempotentAsync("/returns",
            new { returnId = Guid.CreateVersion7(), saleId, registerId = register, items, consumer = new { cpf = "12345678900", name = "X" } },
            Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, none.StatusCode);
        Assert.Contains("returns.consumer_required", await none.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var badCpfBody = await badCpf.Content.ReadAsStringAsync();
        Assert.Contains("returns.invalid_cpf", badCpfBody, StringComparison.Ordinal);
        Assert.DoesNotContain("12345678900", badCpfBody, StringComparison.Ordinal);
        Assert.Equal(0, await Count("select count(*) from returns.returns where sale_id = @id", saleId));
    }
}
