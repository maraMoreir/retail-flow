using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace RetailFlow.IntegrationTests.Sales;

/// <summary>
/// ADR-0011/0030: the integration suite runs through PgBouncer, not around it. Every test
/// in this collection - sales, returns, the Edge sync, the customer replica - uses the Api
/// as configured here, so these two facts are what make the rest of them count.
/// </summary>
[Collection(nameof(SaleApiGroup))]
public sealed class PgBouncerTests(SaleApiFixture api)
{
    [Fact]
    public void TheApisBusinessConnection_IsThePooledOne()
    {
        var configured = new NpgsqlConnectionStringBuilder(api.Services.GetRequiredService<IConfiguration>().GetConnectionString("Postgres"));
        var pooled = new NpgsqlConnectionStringBuilder(api.PooledConnectionString);

        Assert.Equal((pooled.Host, pooled.Port), (configured.Host, configured.Port));
    }

    [Fact]
    public async Task ThePooledConnection_ReachesPostgresFromPgBouncer_NotFromTheTest()
    {
        // Postgres sees who connected: through the pooler, that is the PgBouncer container
        // on the containers' network; directly, it is the Docker host's gateway.
        Assert.NotEqual(await ClientAddressAsync(api.PostgresConnectionString), await ClientAddressAsync(api.PooledConnectionString));
    }

    [Fact]
    public async Task ATransactionScopedLock_IsWhatWorksBehindThePooler()
    {
        // The pattern the returns use (pg_advisory_xact_lock): released at commit, so the
        // server connection goes back to the pool clean. A session lock would stay behind
        // on a backend that the next client - any client - then inherits.
        await using var connection = new NpgsqlConnection(api.PooledConnectionString);
        await connection.OpenAsync();
        await using (var tx = await connection.BeginTransactionAsync())
        {
            await using var take = new NpgsqlCommand("select pg_advisory_xact_lock(424242)", connection, tx);
            await take.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }

        await using var direct = new NpgsqlConnection(api.PostgresConnectionString);
        await direct.OpenAsync();
        await using var held = new NpgsqlCommand("select count(*) from pg_locks where locktype = 'advisory' and objid = 424242", direct);
        Assert.Equal(0L, (long)(await held.ExecuteScalarAsync())!);
    }

    private static async Task<string> ClientAddressAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("select coalesce(host(inet_client_addr()), 'local')", connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
