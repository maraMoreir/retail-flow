using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace RetailFlow.Cashier.Persistence;

public static class DependencyInjection
{
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    public static IServiceCollection AddCashierPersistence(this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<CashierDbContext>(db => db.UseNpgsql(connectionString, npgsql => npgsql
            .MigrationsHistoryTable(MigrationsHistoryTable, CashierDbContext.Schema)
            .EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(5), errorCodesToAdd: null)));
        services.AddScoped<ICashSessionRepository, CashSessionRepository>();
        return services;
    }
}
