using Microsoft.EntityFrameworkCore;
using RetailFlow.Cashier.Persistence.Conversions;

namespace RetailFlow.Cashier.Persistence;

/// <summary>
/// One DbContext per module, in the module's own schema (ADR-0001). It makes a JOIN into
/// another module's tables impossible by construction rather than by convention.
/// </summary>
public sealed class CashierDbContext(DbContextOptions<CashierDbContext> options) : DbContext(options)
{
    public const string Schema = "cashier";

    public DbSet<CashSession> Sessions => Set<CashSession>();

    /// <summary>
    /// Npgsql refuses a DateTimeOffset with a non-UTC offset for timestamptz, and the till
    /// produces store-local times (-03:00). Normalising to UTC loses nothing: timestamptz
    /// stores the instant, and the store's own time zone lives in shared.stores.time_zone.
    /// </summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcDateTimeOffsetConverter>();
        configurationBuilder.Properties<DateTimeOffset?>().HaveConversion<UtcDateTimeOffsetConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(CashierDbContext).Assembly);
    }
}
