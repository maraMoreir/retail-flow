using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Customers;
using RetailFlow.Platform.Persistence;

namespace RetailFlow.Customers.Persistence;

/// <summary>
/// The <c>customers</c> schema (ADR-0027): the replica the stores identify customers
/// against, the audit of every access to it, and the erasures answered. No column holds a
/// CPF - only its keyed fingerprint (<see cref="DocumentFingerprint"/>). EF owns the model
/// and the migrations; the reads and writes go through <see cref="CustomerStore"/>.
/// </summary>
public sealed class CustomersDbContext(DbContextOptions<CustomersDbContext> options) : DbContext(options)
{
    public const string Schema = "customers";

    public DbSet<CustomerRow> Customers => Set<CustomerRow>();

    public DbSet<AccessRow> AccessLog => Set<AccessRow>();

    public DbSet<ErasureRow> Erasures => Set<ErasureRow>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        configurationBuilder.Properties<DateTimeOffset>().HaveConversion<UtcDateTimeOffsetConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.HasDefaultSchema(Schema);

        modelBuilder.Entity<CustomerRow>(b =>
        {
            b.ToTable("customers");
            b.HasKey(c => new { c.TenantId, c.CustomerId });
            b.Property(c => c.TenantId).HasColumnName("tenant_id");
            b.Property(c => c.CustomerId).HasColumnName("customer_id");
            b.Property(c => c.Code).HasColumnName("code").HasMaxLength(64);
            b.Property(c => c.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64);
            b.Property(c => c.Name).HasColumnName("name");
            b.Property(c => c.Source).HasColumnName("source");
            b.Property(c => c.UpdatedAt).HasColumnName("updated_at");

            // Not unique: ERPs do hold the same CPF twice, and refusing the second would
            // stop the sync over the ERP's own data quality. The lookup takes the newest.
            b.HasIndex(c => new { c.TenantId, c.Fingerprint }).HasDatabaseName("customers_fingerprint_ix");
        });

        modelBuilder.Entity<AccessRow>(b =>
        {
            b.ToTable("access_log");
            b.HasKey(a => a.Id);
            b.Property(a => a.Id).HasColumnName("id");
            b.Property(a => a.TenantId).HasColumnName("tenant_id");
            b.Property(a => a.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64);
            b.Property(a => a.CustomerId).HasColumnName("customer_id");
            b.Property(a => a.Actor).HasColumnName("actor");
            b.Property(a => a.StoreId).HasColumnName("store_id");
            b.Property(a => a.Purpose).HasColumnName("purpose");
            b.Property(a => a.Found).HasColumnName("found");
            b.Property(a => a.At).HasColumnName("at");
            b.HasIndex(a => new { a.TenantId, a.Fingerprint, a.At }).HasDatabaseName("access_log_subject_ix");
        });

        modelBuilder.Entity<ErasureRow>(b =>
        {
            b.ToTable("erasures");
            b.HasKey(e => e.Id);
            b.Property(e => e.Id).HasColumnName("id");
            b.Property(e => e.TenantId).HasColumnName("tenant_id");
            b.Property(e => e.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64);
            b.Property(e => e.RequestedBy).HasColumnName("requested_by");
            b.Property(e => e.At).HasColumnName("at");
            b.Property(e => e.Answer).HasColumnName("answer").HasColumnType("jsonb");

            // One erasure per subject: it is also the list the replica refuses to re-import from.
            b.HasIndex(e => new { e.TenantId, e.Fingerprint }).IsUnique().HasDatabaseName("erasures_subject_uk");
        });
    }
}

public sealed class CustomerRow
{
    public Guid TenantId { get; set; }

    public Guid CustomerId { get; set; }

    public string Code { get; set; } = string.Empty;

    public string Fingerprint { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Source { get; set; } = string.Empty;

    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class AccessRow
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public string Fingerprint { get; set; } = string.Empty;

    public Guid? CustomerId { get; set; }

    public string Actor { get; set; } = string.Empty;

    public Guid? StoreId { get; set; }

    public string Purpose { get; set; } = string.Empty;

    public bool Found { get; set; }

    public DateTimeOffset At { get; set; }
}

public sealed class ErasureRow
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    public string Fingerprint { get; set; } = string.Empty;

    public string RequestedBy { get; set; } = string.Empty;

    public DateTimeOffset At { get; set; }

    public string Answer { get; set; } = "{}";
}

public static class DependencyInjection
{
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    /// <param name="fingerprintKey">The HMAC key for CPF fingerprints - a secret, from configuration, never in the database.</param>
    public static IServiceCollection AddCustomersPersistence(this IServiceCollection services, string connectionString, string fingerprintKey)
    {
        services.AddDbContext<CustomersDbContext>(db => db.UseNpgsql(connectionString, npgsql => npgsql
            .MigrationsHistoryTable(MigrationsHistoryTable, CustomersDbContext.Schema)));
        services.AddSingleton(sp => new CustomersDataSource(sp.GetRequiredService<RetailFlow.Platform.Tenancy.TenantDatabase>()));
        services.AddSingleton(DocumentFingerprint.FromSecret(fingerprintKey));
        services.AddSingleton<CustomerStore>();
        return services;
    }
}

internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<CustomersDbContext>
{
    public CustomersDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<CustomersDbContext>()
        .UseNpgsql("Host=localhost;Database=design_time",
            o => o.MigrationsHistoryTable(DependencyInjection.MigrationsHistoryTable, CustomersDbContext.Schema))
        .Options);
}
