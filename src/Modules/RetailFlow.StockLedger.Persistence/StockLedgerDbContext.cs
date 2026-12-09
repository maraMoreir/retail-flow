using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Platform.Persistence;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.ValueObjects;

namespace RetailFlow.StockLedger.Persistence;

/// <summary>The <c>stock_ledger</c> schema (ADR-0001, ADR-0007). Insert-only by design.</summary>
public sealed class StockLedgerDbContext(DbContextOptions<StockLedgerDbContext> options) : DbContext(options)
{
    public const string Schema = "stock_ledger";

    public DbSet<StockMovement> Movements => Set<StockMovement>();

    internal static readonly Dictionary<MovementKind, string> Kinds = new()
    {
        [MovementKind.Sale] = "sale",
        [MovementKind.Purchase] = "purchase",
        [MovementKind.Adjustment] = "adjustment",
        [MovementKind.TransferIn] = "transfer_in",
        [MovementKind.TransferOut] = "transfer_out",
        [MovementKind.Return] = "return",
        [MovementKind.Loss] = "loss",
    };

    internal static readonly Dictionary<StockLocation, string> Locations = new()
    {
        [StockLocation.SalesFloor] = "sales_floor",
        [StockLocation.Quarantine] = "quarantine",
        [StockLocation.Transit] = "transit",
    };

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcDateTimeOffsetConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<StockMovement>(b =>
        {
            b.ToTable("movements");
            b.HasKey(m => new { m.Tenant, m.Id, m.BusinessDate });
            b.Property(m => m.Tenant).HasColumnName("tenant_id").HasConversion(v => v.Value, v => TenantId.From(v));
            b.Property(m => m.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(m => m.BusinessDate).HasColumnName("business_date").HasConversion(v => v.Value, v => BusinessDate.From(v));
            b.Property(m => m.OccurredAt).HasColumnName("occurred_at");
            b.Property(m => m.Store).HasColumnName("store_id").HasConversion(v => v.Value, v => StoreId.From(v));
            b.Property(m => m.Product).HasColumnName("product_code").HasMaxLength(64).HasConversion(v => v.Value, v => new ProductCode(v));
            b.Property(m => m.Location).HasColumnName("location").HasConversion(StoredCodes.Converter(Locations));
            b.Property(m => m.Kind).HasColumnName("kind").HasConversion(StoredCodes.Converter(Kinds));
            b.Property(m => m.Quantity).HasColumnName("quantity").HasColumnType("numeric(15,4)");
            b.Property(m => m.ReferenceId).HasColumnName("reference_id");
            b.Property(m => m.Reason).HasColumnName("reason");
            b.HasIndex(m => new { m.Tenant, m.Store, m.Product, m.BusinessDate, m.OccurredAt }).HasDatabaseName("movements_balance_ix");
        });
    }
}

public static class DependencyInjection
{
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    public static IServiceCollection AddStockLedgerPersistence(this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<StockLedgerDbContext>(db => db.UseNpgsql(connectionString, npgsql => npgsql
            .MigrationsHistoryTable(MigrationsHistoryTable, StockLedgerDbContext.Schema)));
        return services;
    }
}

internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<StockLedgerDbContext>
{
    public StockLedgerDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<StockLedgerDbContext>()
        .UseNpgsql("Host=localhost;Database=design_time",
            o => o.MigrationsHistoryTable(DependencyInjection.MigrationsHistoryTable, StockLedgerDbContext.Schema))
        .Options);
}
