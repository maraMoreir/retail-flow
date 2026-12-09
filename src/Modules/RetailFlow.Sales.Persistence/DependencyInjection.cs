using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;

namespace RetailFlow.Sales.Persistence;

public static class DependencyInjection
{
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    /// <summary>
    /// No EF retry strategy: this context owns the SharedTransaction of a sale, and the
    /// retry is the client's, with the same Idempotency-Key.
    /// </summary>
    public static IServiceCollection AddSalesPersistence(this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<SalesDbContext>(db => db.UseNpgsql(connectionString, npgsql => npgsql
            .MigrationsHistoryTable(MigrationsHistoryTable, SalesDbContext.Schema)));
        services.AddScoped<ISaleRepository, SaleRepository>();
        services.AddScoped<RetailFlow.Sales.Audit.IDayAuditStore, DayAuditStore>();
        return services;
    }
}

/// <summary>Lets `dotnet ef` build the model without starting a host. Never used at runtime.</summary>
internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<SalesDbContext>
{
    public SalesDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<SalesDbContext>()
        .UseNpgsql("Host=localhost;Database=design_time",
            o => o.MigrationsHistoryTable(DependencyInjection.MigrationsHistoryTable, SalesDbContext.Schema))
        .Options);
}
