using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace RetailFlow.Platform.Persistence;

/// <summary>Lets dotnet ef build the model without starting a host. Never used at runtime.</summary>
internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<SharedDbContext>
{
    public SharedDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<SharedDbContext>()
        .UseNpgsql("Host=localhost;Database=design_time",
            o => o.MigrationsHistoryTable(DependencyInjection.MigrationsHistoryTable, SharedDbContext.Schema))
        .Options);
}
