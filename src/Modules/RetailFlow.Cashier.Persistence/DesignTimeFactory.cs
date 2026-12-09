using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace RetailFlow.Cashier.Persistence;

/// <summary>Lets `dotnet ef` build the model without starting a host. Never used at runtime.</summary>
internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<CashierDbContext>
{
    public CashierDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<CashierDbContext>()
        .UseNpgsql("Host=localhost;Database=design_time",
            o => o.MigrationsHistoryTable(DependencyInjection.MigrationsHistoryTable, CashierDbContext.Schema))
        .Options);
}
