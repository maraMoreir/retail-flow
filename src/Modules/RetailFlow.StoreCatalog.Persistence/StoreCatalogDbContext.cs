using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Platform.Persistence;

namespace RetailFlow.StoreCatalog.Persistence;

/// <summary>
/// The <c>store_catalog</c> schema: the replica of the ERP's catalog and prices the stores
/// sell from (ADR-0020). Written only by the CatalogChanged handler, read by the edge feed.
/// Every write takes the next value of one sequence, which is what a store asks "what
/// changed since" with - a watermark that cannot skip a row the way a clock can.
/// </summary>
public sealed class StoreCatalogDbContext(DbContextOptions<StoreCatalogDbContext> options) : DbContext(options)
{
    public const string Schema = "store_catalog";
    public const string ChangeSequence = "change_seq";

    public DbSet<ReplicaProduct> Products => Set<ReplicaProduct>();

    public DbSet<ReplicaPriceRule> PriceRules => Set<ReplicaPriceRule>();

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
        modelBuilder.HasSequence<long>(ChangeSequence);

        modelBuilder.Entity<ReplicaProduct>(b =>
        {
            b.ToTable("products");
            b.HasKey(p => new { p.TenantId, p.Code });
            b.Property(p => p.TenantId).HasColumnName("tenant_id");
            b.Property(p => p.Code).HasColumnName("code").HasMaxLength(64);
            b.Property(p => p.ProductId).HasColumnName("product_id");
            b.Property(p => p.Description).HasColumnName("description");
            b.Property(p => p.Gtin).HasColumnName("gtin");
            b.Property(p => p.Ncm).HasColumnName("ncm");
            b.Property(p => p.Cest).HasColumnName("cest");
            b.Property(p => p.Unit).HasColumnName("unit");
            b.Property(p => p.Tax).HasColumnName("tax").HasColumnType("jsonb");
            b.Property(p => p.Source).HasColumnName("source");
            b.Property(p => p.Active).HasColumnName("active");
            b.Property(p => p.UpdatedAt).HasColumnName("updated_at");
            b.Property(p => p.ChangeSeq).HasColumnName("change_seq");
            b.Property(p => p.SourceAt).HasColumnName("source_at");
            b.HasIndex(p => new { p.TenantId, p.ChangeSeq }).HasDatabaseName("products_feed_ix");
            b.HasIndex(p => new { p.TenantId, p.ProductId }).IsUnique().HasDatabaseName("products_id_uk");
        });

        modelBuilder.Entity<ReplicaPriceRule>(b =>
        {
            b.ToTable("price_rules");
            b.HasKey(r => new { r.TenantId, r.Id });
            b.Property(r => r.TenantId).HasColumnName("tenant_id");
            b.Property(r => r.Id).HasColumnName("id");
            b.Property(r => r.ProductCode).HasColumnName("product_code").HasMaxLength(64);
            b.Property(r => r.Kind).HasColumnName("kind");
            b.Property(r => r.Price).HasColumnName("price").HasColumnType("numeric(21,10)");
            b.Property(r => r.ValidFrom).HasColumnName("valid_from");
            b.Property(r => r.ValidTo).HasColumnName("valid_to");
            b.Property(r => r.Source).HasColumnName("source");
            b.Property(r => r.Active).HasColumnName("active");
            b.Property(r => r.ChangeSeq).HasColumnName("change_seq");
            b.Property(r => r.SourceAt).HasColumnName("source_at");
            b.HasIndex(r => new { r.TenantId, r.ChangeSeq }).HasDatabaseName("price_rules_feed_ix");
        });
    }
}

public sealed class ReplicaProduct
{
    public Guid TenantId { get; set; }

    public string Code { get; set; } = string.Empty;

    public Guid ProductId { get; set; }

    public string Description { get; set; } = string.Empty;

    public string? Gtin { get; set; }

    public string? Ncm { get; set; }

    public string? Cest { get; set; }

    public string Unit { get; set; } = "UN";

    /// <summary>The ERP's tax classification, as JSON - the PDV applies it, never decides it.</summary>
    public string? Tax { get; set; }

    public string Source { get; set; } = string.Empty;

    public bool Active { get; set; } = true;

    public DateTimeOffset UpdatedAt { get; set; }

    public long ChangeSeq { get; set; }

    /// <summary>When the connector read this version from the ERP: an older reading arriving late is ignored.</summary>
    public DateTimeOffset? SourceAt { get; set; }
}

public sealed class ReplicaPriceRule
{
    public Guid TenantId { get; set; }

    public string Id { get; set; } = string.Empty;

    public string ProductCode { get; set; } = string.Empty;

    public string Kind { get; set; } = "list";

    public decimal Price { get; set; }

    public DateTimeOffset ValidFrom { get; set; }

    public DateTimeOffset? ValidTo { get; set; }

    public string Source { get; set; } = string.Empty;

    public bool Active { get; set; } = true;

    public long ChangeSeq { get; set; }

    /// <summary>When the connector read this version from the ERP: an older reading arriving late is ignored.</summary>
    public DateTimeOffset? SourceAt { get; set; }
}

public static class DependencyInjection
{
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    public static IServiceCollection AddStoreCatalogPersistence(this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<StoreCatalogDbContext>(db => db.UseNpgsql(connectionString, npgsql => npgsql
            .MigrationsHistoryTable(MigrationsHistoryTable, StoreCatalogDbContext.Schema)));
        services.AddSingleton(sp => new StoreCatalogDataSource(sp.GetRequiredService<RetailFlow.Platform.Tenancy.TenantDatabase>()));
        services.AddSingleton<CatalogReplica>();
        services.AddSingleton<CatalogFeedReader>();
        return services;
    }
}

internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<StoreCatalogDbContext>
{
    public StoreCatalogDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<StoreCatalogDbContext>()
        .UseNpgsql("Host=localhost;Database=design_time",
            o => o.MigrationsHistoryTable(DependencyInjection.MigrationsHistoryTable, StoreCatalogDbContext.Schema))
        .Options);
}
