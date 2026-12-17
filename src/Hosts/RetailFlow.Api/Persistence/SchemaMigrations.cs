using Microsoft.EntityFrameworkCore;
using RetailFlow.Cashier.Persistence;
using RetailFlow.Customers.Persistence;
using RetailFlow.Payments.Persistence;
using RetailFlow.Platform.Persistence;
using RetailFlow.Returns.Persistence;
using RetailFlow.Sales.Persistence;
using RetailFlow.StockLedger.Persistence;
using RetailFlow.StoreCatalog.Persistence;

namespace RetailFlow.Api.Persistence;

internal static class SchemaMigrations
{
    /// <summary>
    /// Each module migrates its own schema, with its own history table. DDL and the
    /// migration lock want a session of their own, so when a direct session connection is
    /// configured the migrations take it instead of the pooled one behind PgBouncer
    /// (ADR-0011) - the application itself never needs it.
    /// </summary>
    public static async Task MigrateModuleSchemasAsync(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        // DDL is the owner's: the application role the contexts normally use may not run it (ADR-0014).
        var session = app.Configuration.GetConnectionString(RetailFlow.Platform.DependencyInjection.SessionConnectionName)
            ?? app.Configuration.GetConnectionString("Postgres");

        DbContext[] contexts =
        [
            services.GetRequiredService<SharedDbContext>(),
            services.GetRequiredService<CashierDbContext>(),
            services.GetRequiredService<SalesDbContext>(),
            services.GetRequiredService<PaymentsDbContext>(),
            services.GetRequiredService<StockLedgerDbContext>(),
            services.GetRequiredService<StoreCatalogDbContext>(),
            services.GetRequiredService<ReturnsDbContext>(),
            services.GetRequiredService<CustomersDbContext>(),
        ];

        foreach (var context in contexts)
        {
            if (!string.IsNullOrWhiteSpace(session)) context.Database.SetConnectionString(session);
            await context.Database.MigrateAsync();
        }
    }
}
