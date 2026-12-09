using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace RetailFlow.Cashier.Persistence;

public static class DependencyInjection
{
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    /// <summary>
    /// No EF retry strategy: this context joins the SharedTransaction of a sale, and EF
    /// refuses a retrying strategy inside a user-started transaction. The retry is the
    /// client's, with the same Idempotency-Key.
    /// </summary>
    public static IServiceCollection AddCashierPersistence(this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<CashierDbContext>(db => db.UseNpgsql(connectionString, npgsql => npgsql
            .MigrationsHistoryTable(MigrationsHistoryTable, CashierDbContext.Schema)));
        services.AddScoped<ICashSessionRepository, CashSessionRepository>();
        return services;
    }
}
