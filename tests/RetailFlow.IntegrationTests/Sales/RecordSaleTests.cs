using System.Net;
using System.Net.Http.Json;
using Npgsql;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>
/// Fase 1's "done when": a sale repeated with the same key duplicates neither the sale,
/// nor the payment, nor the stock movement - nor the event the rest of the chain reacts to.
/// </summary>
[Collection(nameof(SaleApiGroup))]
public sealed class RecordSaleTests(SaleApiFixture api)
{
    private static int _register;

    /// <summary>Each test on its own register, so their cash sessions never interfere.</summary>
    private static string NextRegister() => $"R{Interlocked.Increment(ref _register):000}";

    private static async Task<string> OpenSessionAsync(HttpClient client, decimal openingFloat = 100m)
    {
        var register = NextRegister();
        var opened = await client.PostIdempotentAsync("/cash-sessions", new
        {
            sessionId = Guid.CreateVersion7(),
            registerId = register,
            operatorId = Guid.CreateVersion7(),
            businessDate = "2026-11-14",
            openingFloat,
        }, Guid.CreateVersion7());
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        return register;
    }

    private static object Sale(Guid saleId, string register, long sequence = 1, decimal cash = 50m) => new
    {
        saleId,
        registerId = register,
        sequence,
        lines = new object[]
        {
            new { product = "7891000100103", quantity = 2m, unitPrice = 9.90m, pricing = new { unitPriceRuleId = "promo-cafe" } },
            new { product = "2000000004521", quantity = 0.385m, unitPrice = 49.999m },
        },
        payments = new object[]
        {
            new { method = "debit", amount = 20m, acquirerNsu = $"NSU-{saleId:N}", tefTransactionId = $"SITEF-{saleId:N}", authorizationCode = "A1B2" },
            new { method = "cash", amount = cash },
        },
    };

    private Task<long> Count(string table, Guid saleId, string column = "sale_id") =>
        api.CountAsync($"select count(*) from {table} where {column} = @id", ("id", saleId));

    [Fact]
    public async Task TheSameKeyTwice_RecordsOneSale_OnePaymentPerTender_OneMovementPerLine_AndOneEvent()
    {
        using var client = api.Client();
        var register = await OpenSessionAsync(client);
        await api.DrainEventsAsync(TimeSpan.Zero);
        var saleId = Guid.CreateVersion7();
        var key = Guid.CreateVersion7();

        var first = await client.PostIdempotentAsync("/sales", Sale(saleId, register), key);
        var retry = await client.PostIdempotentAsync("/sales", Sale(saleId, register), key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.True(retry.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(await first.Content.ReadAsStringAsync(), await retry.Content.ReadAsStringAsync());

        Assert.Equal(1, await Count("sales.sales", saleId, "id"));
        Assert.Equal(2, await Count("sales.sale_items", saleId));
        Assert.Equal(1, await api.CountAsync(
            "select count(*) from sales.sale_items where sale_id = @id and pricing_context ->> 'UnitPriceRuleId' = 'promo-cafe'", ("id", saleId)));
        Assert.Equal(2, await Count("payments.transactions", saleId));
        Assert.Equal(2, await Count("stock_ledger.movements", saleId, "reference_id"));

        var events = (await api.DrainEventsAsync(TimeSpan.FromSeconds(3))).Where(e => e.Contains(saleId.ToString(), StringComparison.Ordinal)).ToList();
        Assert.Single(events);
    }

    /// <summary>
    /// An item taken off the cart at the till reaches the cloud with its reason (Fase 9):
    /// a cancelled line, for audit - it charges nothing and moves no stock.
    /// </summary>
    [Fact]
    public async Task AnItemTakenOffTheCart_IsRecordedCancelled_WithItsReason_AndMovesNothing()
    {
        using var client = api.Client();
        var register = await OpenSessionAsync(client);
        var saleId = Guid.CreateVersion7();
        var body = new
        {
            saleId,
            registerId = register,
            sequence = 1L,
            lines = new object[] { new { product = "7891000100103", quantity = 1m, unitPrice = 9.90m } },
            payments = new object[] { new { method = "cash", amount = 10m } },
            voids = new object[] { new { product = "7891000200200", quantity = 2m, unitPrice = 5.29m, reason = "Desistência do cliente" } },
        };

        var recorded = await client.PostIdempotentAsync("/sales", body, Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.Created, recorded.StatusCode);
        Assert.Equal(9.90m, (await recorded.Content.ReadFromJsonAsync<SaleRecordedBody>())!.Total);
        Assert.Equal(1, await api.CountAsync(
            "select count(*) from sales.sale_items where sale_id = @id and cancelled and cancellation_reason = 'Desistência do cliente'", ("id", saleId)));
        Assert.Equal(1, await Count("stock_ledger.movements", saleId, "reference_id")); // only the item sold
    }

    private sealed record SaleRecordedBody(decimal Total);

    [Fact]
    public async Task ConcurrentDuplicates_StillRecordExactlyOneSale()
    {
        // Five copies in flight at once - a till retrying while the first is still
        // running. Postgres serialises them on the key's row; the losers replay.
        using var client = api.Client();
        var register = await OpenSessionAsync(client);
        var saleId = Guid.CreateVersion7();
        var key = Guid.CreateVersion7();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.PostIdempotentAsync("/sales", Sale(saleId, register), key)));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));
        Assert.Equal(1, await Count("sales.sales", saleId, "id"));
        Assert.Equal(2, await Count("payments.transactions", saleId));
        Assert.Equal(2, await Count("stock_ledger.movements", saleId, "reference_id"));
    }

    [Fact]
    public async Task TheSameKeyWithAnotherBody_IsAClientBug_NotARetry()
    {
        using var client = api.Client();
        var register = await OpenSessionAsync(client);
        var key = Guid.CreateVersion7();
        var saleId = Guid.CreateVersion7();

        await client.PostIdempotentAsync("/sales", Sale(saleId, register), key);
        var other = await client.PostIdempotentAsync("/sales", Sale(saleId, register, cash: 60m), key);

        Assert.Equal(HttpStatusCode.Conflict, other.StatusCode);
    }

    [Fact]
    public async Task TheSameSaleUnderANewKey_IsCaughtByTheNaturalKey()
    {
        using var client = api.Client();
        var register = await OpenSessionAsync(client);

        var first = await client.PostIdempotentAsync("/sales", Sale(Guid.CreateVersion7(), register, sequence: 7), Guid.CreateVersion7());
        var again = await client.PostIdempotentAsync("/sales", Sale(Guid.CreateVersion7(), register, sequence: 7), Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("sales.duplicate_transaction", await again.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ARejectedSale_LeavesNothingBehind_AndTheKeyCanBeRetried()
    {
        using var client = api.Client();
        var register = await OpenSessionAsync(client);
        var saleId = Guid.CreateVersion7();
        var key = Guid.CreateVersion7();
        await api.DrainEventsAsync(TimeSpan.Zero);

        var underpaid = await client.PostIdempotentAsync("/sales", Sale(saleId, register, cash: 1m), key);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, underpaid.StatusCode);
        Assert.Equal(0, await Count("sales.sales", saleId, "id"));
        Assert.Equal(0, await Count("payments.transactions", saleId));
        Assert.Equal(0, await Count("stock_ledger.movements", saleId, "reference_id"));
        Assert.DoesNotContain(await api.DrainEventsAsync(TimeSpan.FromSeconds(2)), e => e.Contains(saleId.ToString(), StringComparison.Ordinal));

        // Nothing was committed, the key included - the till may fix the sale and resend it.
        var fixedUp = await client.PostIdempotentAsync("/sales", Sale(saleId, register), key);
        Assert.Equal(HttpStatusCode.Created, fixedUp.StatusCode);
    }

    [Fact]
    public async Task TheCashSession_ExpectsTheCashKept_NotTheCashTendered()
    {
        // 2 x 9.90 + 0.385 kg x 49.999 (19.249615 -> 19.25) = 39.05. Debit 20.00, cash 50.00:
        // change 30.95, so the drawer keeps 19.05 on top of the 100.00 float.
        using var client = api.Client();
        var register = await OpenSessionAsync(client);
        var response = await client.PostIdempotentAsync("/sales", Sale(Guid.CreateVersion7(), register), Guid.CreateVersion7());
        var body = await response.Content.ReadFromJsonAsync<Recorded>();

        Assert.Equal(39.05m, body!.Total);
        Assert.Equal(30.95m, body.Change);

        var expected = await api.CountAsync(
            "select ((expected_by_method ->> 'cash')::numeric * 100)::bigint from cashier.sessions where register_id = @r and store_id = @s",
            ("r", register), ("s", SaleApiFixture.StoreId));
        Assert.Equal(11905, expected);
    }

    [Fact]
    public async Task WithoutAnIdempotencyKey_TheWriteIsRefused()
    {
        using var client = api.Client();

        var response = await client.PostAsJsonAsync("/sales", new { });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task WithoutAnOpenSession_ThereIsNoSale()
    {
        using var client = api.Client();

        var response = await client.PostIdempotentAsync("/sales", Sale(Guid.CreateVersion7(), "NO-SESSION"), Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("sales.no_open_session", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheStockLedger_RefusesEdits()
    {
        using var client = api.Client();
        var register = await OpenSessionAsync(client);
        var saleId = Guid.CreateVersion7();
        await client.PostIdempotentAsync("/sales", Sale(saleId, register), Guid.CreateVersion7());

        await using var connection = new NpgsqlConnection(api.PostgresConnectionString);
        await connection.OpenAsync();
        await using var update = new NpgsqlCommand("update stock_ledger.movements set quantity = 0.001 where reference_id = @id", connection);
        update.Parameters.AddWithValue("id", saleId);

        var ex = await Assert.ThrowsAsync<PostgresException>(() => update.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.RestrictViolation, ex.SqlState);
    }

    private sealed record Recorded(Guid SaleId, string TransactionKey, decimal Total, decimal Change, string Currency);
}

[CollectionDefinition(nameof(SaleApiGroup))]
public sealed class SaleApiGroup : ICollectionFixture<SaleApiFixture>;
