using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Platform.Persistence;

namespace RetailFlow.Returns.Persistence;

/// <summary>
/// The <c>returns</c> schema (ADR-0001, ADR-0017). Partitioned by business date like
/// sales (ADR-0010): the key carries it, and retention drops whole partitions.
/// </summary>
public sealed class ReturnsDbContext(DbContextOptions<ReturnsDbContext> options) : DbContext(options)
{
    public const string Schema = "returns";

    internal DbSet<ReturnRow> Returns => Set<ReturnRow>();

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

        modelBuilder.Entity<ReturnRow>(b =>
        {
            b.ToTable("returns", t => t.HasCheckConstraint("returns_total_ck", "total > 0"));
            b.HasKey(r => new { r.TenantId, r.Id, r.BusinessDate });
            b.Property(r => r.TenantId).HasColumnName("tenant_id");
            b.Property(r => r.Id).HasColumnName("id");
            b.Property(r => r.StoreId).HasColumnName("store_id");
            b.Property(r => r.BusinessDate).HasColumnName("business_date");
            b.Property(r => r.SaleId).HasColumnName("sale_id");
            b.Property(r => r.SessionId).HasColumnName("session_id");
            b.Property(r => r.SaleKey).HasColumnName("sale_key").HasMaxLength(200);
            b.Property(r => r.ExchangeId).HasColumnName("exchange_id");
            b.Property(r => r.OperatorId).HasColumnName("operator_id");
            b.Property(r => r.ApprovedBy).HasColumnName("approved_by");
            b.Property(r => r.Status).HasColumnName("status").HasMaxLength(20);
            b.Property(r => r.Currency).HasColumnName("currency").HasMaxLength(3);
            b.Property(r => r.Total).HasColumnName("total").HasColumnType("numeric(15,2)");
            b.Property(r => r.OpenedAt).HasColumnName("opened_at");
            b.Property(r => r.CompletedAt).HasColumnName("completed_at");
            b.HasIndex(r => new { r.TenantId, r.SaleId }).HasDatabaseName("returns_sale_ix");
            b.HasIndex(r => new { r.TenantId, r.ExchangeId }).HasDatabaseName("returns_exchange_ix").HasFilter("exchange_id is not null");

            b.HasMany(r => r.Items).WithOne().HasForeignKey(i => new { i.TenantId, i.ReturnId, i.BusinessDate });
            b.HasMany(r => r.Refunds).WithOne().HasForeignKey(i => new { i.TenantId, i.ReturnId, i.BusinessDate });
        });

        modelBuilder.Entity<ReturnItemRow>(b =>
        {
            b.ToTable("return_items", t =>
            {
                t.HasCheckConstraint("return_items_quantity_ck", "quantity > 0");
                t.HasCheckConstraint("return_items_reason_ck", "reason in ('defect', 'regret', 'divergence', 'warranty')");
                // A defect never goes back to sellable stock (ADR-0017): the row cannot say otherwise.
                t.HasCheckConstraint("return_items_quarantine_ck", "reason <> 'defect' or to_quarantine");
            });
            b.HasKey(i => new { i.TenantId, i.ReturnId, i.ItemNumber, i.BusinessDate });
            b.Property(i => i.TenantId).HasColumnName("tenant_id");
            b.Property(i => i.BusinessDate).HasColumnName("business_date");
            b.Property(i => i.ReturnId).HasColumnName("return_id");
            b.Property(i => i.ItemNumber).HasColumnName("item_number");
            b.Property(i => i.SaleLine).HasColumnName("sale_line");
            b.Property(i => i.ProductCode).HasColumnName("product_code").HasMaxLength(64);
            b.Property(i => i.Quantity).HasColumnName("quantity").HasColumnType("numeric(15,4)");
            b.Property(i => i.Reason).HasColumnName("reason").HasMaxLength(20);
            b.Property(i => i.ToQuarantine).HasColumnName("to_quarantine");
            b.Property(i => i.Refund).HasColumnName("refund").HasColumnType("numeric(15,2)");
        });

        modelBuilder.Entity<ReturnRefundRow>(b =>
        {
            b.ToTable("return_refunds", t => t.HasCheckConstraint("return_refunds_amount_ck", "amount > 0"));
            b.HasKey(r => new { r.TenantId, r.ReturnId, r.PaymentIndex, r.BusinessDate });
            b.Property(r => r.TenantId).HasColumnName("tenant_id");
            b.Property(r => r.BusinessDate).HasColumnName("business_date");
            b.Property(r => r.ReturnId).HasColumnName("return_id");
            b.Property(r => r.PaymentIndex).HasColumnName("payment_index");
            b.Property(r => r.Method).HasColumnName("method").HasMaxLength(20);
            b.Property(r => r.Amount).HasColumnName("amount").HasColumnType("numeric(15,2)");
        });
    }
}

internal sealed class ReturnRow
{
    public Guid TenantId { get; set; }

    public Guid Id { get; set; }

    public Guid StoreId { get; set; }

    public DateOnly BusinessDate { get; set; }

    public Guid SaleId { get; set; }

    /// <summary>The cash session the refund left from - who answers for the drawer.</summary>
    public Guid SessionId { get; set; }

    public string SaleKey { get; set; } = string.Empty;

    public Guid? ExchangeId { get; set; }

    public Guid OperatorId { get; set; }

    public Guid? ApprovedBy { get; set; }

    public string Status { get; set; } = string.Empty;

    public string Currency { get; set; } = string.Empty;

    public decimal Total { get; set; }

    public DateTimeOffset OpenedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public List<ReturnItemRow> Items { get; set; } = [];

    public List<ReturnRefundRow> Refunds { get; set; } = [];
}

internal sealed class ReturnItemRow
{
    public Guid TenantId { get; set; }

    public Guid ReturnId { get; set; }

    public DateOnly BusinessDate { get; set; }

    /// <summary>One sale line can come back in parts with different reasons (one defective, one regretted).</summary>
    public int ItemNumber { get; set; }

    public int SaleLine { get; set; }

    public string ProductCode { get; set; } = string.Empty;

    public decimal Quantity { get; set; }

    public string Reason { get; set; } = string.Empty;

    public bool ToQuarantine { get; set; }

    public decimal Refund { get; set; }
}

/// <summary>How much of each original tender this return gave back - what the next return of the same sale cannot give again.</summary>
internal sealed class ReturnRefundRow
{
    public Guid TenantId { get; set; }

    public Guid ReturnId { get; set; }

    public DateOnly BusinessDate { get; set; }

    public int PaymentIndex { get; set; }

    public string Method { get; set; } = string.Empty;

    public decimal Amount { get; set; }
}

public static class DependencyInjection
{
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    public static IServiceCollection AddReturnsPersistence(this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<ReturnsDbContext>(db => db.UseNpgsql(connectionString, npgsql => npgsql
            .MigrationsHistoryTable(MigrationsHistoryTable, ReturnsDbContext.Schema)));
        services.AddScoped<IReturnRepository, ReturnRepository>();
        return services;
    }
}

/// <summary>Lets `dotnet ef` build the model without starting a host. Never used at runtime.</summary>
internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<ReturnsDbContext>
{
    public ReturnsDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<ReturnsDbContext>()
        .UseNpgsql("Host=localhost;Database=design_time",
            o => o.MigrationsHistoryTable(DependencyInjection.MigrationsHistoryTable, ReturnsDbContext.Schema))
        .Options);
}
