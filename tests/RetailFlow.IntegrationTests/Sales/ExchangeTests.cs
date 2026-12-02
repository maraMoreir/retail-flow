using System.Net;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>
/// ADR-0017 on real Postgres: an exchange is a return and a new sale sharing one id. The
/// return becomes store credit that the new sale spends; if the new sale is refused, the
/// return never happened - no record, no stock back, no credit, no event.
/// </summary>
[Collection(nameof(SaleApiGroup))]
public sealed class ExchangeTests(SaleApiFixture api)
{
    private static int _register;

    private static readonly object Consumer = new
    {
        cpf = "12345678909", name = "MARIA DA SILVA", street = "Rua B", number = "20", district = "Vila Nova",
        cityCode = 3550308, city = "Sao Paulo", state = "SP", zipCode = "02002000",
    };

    private static string NextRegister() => $"X{Interlocked.Increment(ref _register):000}";

    /// <summary>Two coffees at 9.90, paid in cash, at a register of its own.</summary>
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
            lines = new object[] { new { product = "7891000100103", quantity = 2m, unitPrice = 9.90m } },
            payments = new object[] { new { method = "cash", amount = 19.80m } },
        }, Guid.CreateVersion7());
        Assert.Equal(HttpStatusCode.Created, sold.StatusCode);
        return (client, register, saleId);
    }

    /// <summary>One coffee back (9.90 of credit) for a 15.00 item: 9.90 in store credit, the rest in cash.</summary>
    private static object Exchange(Guid exchangeId, Guid soldId, string register, Guid newSaleId, decimal credit = 9.90m, decimal cash = 5.10m, long sequence = 2) => new
    {
        exchangeId,
        @return = new
        {
            returnId = Guid.CreateVersion7(), saleId = soldId, registerId = register,
            items = new object[] { new { saleLine = 1, quantity = 1m, reason = "regret" } }, consumer = Consumer,
        },
        sale = new
        {
            saleId = newSaleId, registerId = register, sequence,
            lines = new object[] { new { product = "7891000300300", quantity = 1m, unitPrice = 15.00m } },
            payments = new object[] { new { method = "store_credit", amount = credit }, new { method = "cash", amount = cash } },
        },
    };

    private Task<long> Count(string sql, Guid id) => api.CountAsync(sql, ("id", id));

    [Fact]
    public async Task AnExchange_IsAReturnAndASale_LinkedByOneId_PaidWithTheReturnsCredit()
    {
        var (client, register, soldId) = await SoldAsync();
        using var _ = client;
        var exchangeId = Guid.CreateVersion7();
        var newSaleId = Guid.CreateVersion7();
        var key = Guid.CreateVersion7();

        var body = Exchange(exchangeId, soldId, register, newSaleId); // the same body: a replay, not a second exchange

        var first = await client.PostIdempotentAsync("/exchanges", body, key);
        var replay = await client.PostIdempotentAsync("/exchanges", body, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
        Assert.Equal(1, await Count("select count(*) from returns.returns where exchange_id = @id and total = 9.90", exchangeId));
        Assert.Equal(1, await Count("select count(*) from sales.sales where exchange_id = @id and id = '" + newSaleId + "'", exchangeId));

        // The credit is a refund the new sale spends: nothing goes back to the original cash.
        Assert.Equal(1, await Count(
            "select count(*) from payments.transactions t join returns.returns r on r.id = t.return_id " +
            "where r.exchange_id = @id and t.method = 'store_credit' and t.status = 'refunded' and t.amount = 9.90", exchangeId));
        Assert.Equal(0, await Count(
            "select count(*) from payments.transactions t join returns.returns r on r.id = t.return_id where r.exchange_id = @id and t.method = 'cash'", exchangeId));
        Assert.Equal(1, await Count(
            "select count(*) from payments.transactions where sale_id = @id and method = 'store_credit' and amount = 9.90", newSaleId));
        Assert.Equal(1, await Count(
            "select count(*) from stock_ledger.movements m join returns.returns r on r.id = m.reference_id where r.exchange_id = @id and m.kind = 'return'", exchangeId));
    }

    [Fact]
    public async Task WhenTheNewSaleIsRefused_TheReturnDoesNotHappenEither()
    {
        var (client, register, soldId) = await SoldAsync();
        using var _ = client;
        var exchangeId = Guid.CreateVersion7();

        // Sequence 1 is the sale being returned: the new sale collides with it and is refused.
        var refused = await client.PostIdempotentAsync("/exchanges", Exchange(exchangeId, soldId, register, Guid.CreateVersion7(), sequence: 1), Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("sales.duplicate_transaction", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, await Count("select count(*) from returns.returns where exchange_id = @id", exchangeId));
        Assert.Equal(0, await Count("select count(*) from returns.returns where sale_id = @id", soldId));
        Assert.Equal(0, await Count("select count(*) from stock_ledger.movements where kind = 'return' and reference_id in (select id from returns.returns where sale_id = @id)", soldId));

        // And the coffee can still come back: nothing of the refused attempt holds it.
        var retried = await client.PostIdempotentAsync("/exchanges", Exchange(Guid.CreateVersion7(), soldId, register, Guid.CreateVersion7()), Guid.CreateVersion7());
        Assert.Equal(HttpStatusCode.Created, retried.StatusCode);
    }

    [Fact]
    public async Task TheNewSale_MustSpendExactlyTheCredit()
    {
        var (client, register, soldId) = await SoldAsync();
        using var _ = client;

        var tooLittle = await client.PostIdempotentAsync("/exchanges",
            Exchange(Guid.CreateVersion7(), soldId, register, Guid.CreateVersion7(), credit: 5m, cash: 10m), Guid.CreateVersion7());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLittle.StatusCode);
        Assert.Contains("exchanges.credit_mismatch", await tooLittle.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(0, await Count("select count(*) from returns.returns where sale_id = @id", soldId));
    }
}
