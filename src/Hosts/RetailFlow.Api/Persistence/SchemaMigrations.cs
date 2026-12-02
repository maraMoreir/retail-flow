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
    /// <summary>Each module migrates its own schema, with its own history table.</summary>
    public static async Task MigrateModuleSchemasAsync(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;

        await services.GetRequiredService<SharedDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<CashierDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<SalesDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<PaymentsDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<StockLedgerDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<StoreCatalogDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<ReturnsDbContext>().Database.MigrateAsync();
        await services.GetRequiredService<CustomersDbContext>().Database.MigrateAsync();
    }
}
