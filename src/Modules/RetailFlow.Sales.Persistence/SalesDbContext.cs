using Microsoft.EntityFrameworkCore;
using RetailFlow.Platform.Persistence;

namespace RetailFlow.Sales.Persistence;

/// <summary>
/// The <c>sales</c> schema (ADR-0001). It is also the context the sale's outbox envelope
/// is enrolled in: Wolverine writes the envelope on this context's connection and
/// transaction, which every other module context of the unit joins.
/// </summary>
public sealed class SalesDbContext(DbContextOptions<SalesDbContext> options) : DbContext(options)
{
    public const string Schema = "sales";

    internal DbSet<SaleRow> Sales => Set<SaleRow>();

    internal DbSet<DayAuditRow> DayAudits => Set<DayAuditRow>();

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

        modelBuilder.Entity<SaleRow>(b =>
        {
            b.ToTable("sales");

            // business_date in the key: the table is partitioned by it, and Postgres
            // requires the partition key in every unique constraint.
            b.HasKey(s => new { s.TenantId, s.Id, s.BusinessDate });
            b.Property(s => s.TenantId).HasColumnName("tenant_id");
            b.Property(s => s.Id).HasColumnName("id");
            b.Property(s => s.BusinessDate).HasColumnName("business_date");
            b.Property(s => s.StoreId).HasColumnName("store_id");
            b.Property(s => s.RegisterId).HasColumnName("register_id");
            b.Property(s => s.TranSeq).HasColumnName("tran_seq");
            b.Property(s => s.SessionId).HasColumnName("session_id");
            b.Property(s => s.OperatorId).HasColumnName("operator_id");
            b.Property(s => s.Status).HasColumnName("status");
            b.Property(s => s.Currency).HasColumnName("currency").HasMaxLength(3);
            b.Property(s => s.GrossAmount).HasColumnName("gross_amount").HasColumnType("numeric(15,2)");
            b.Property(s => s.DiscountAmount).HasColumnName("discount_amount").HasColumnType("numeric(15,2)");
            b.Property(s => s.SaleDiscount).HasColumnName("sale_discount").HasColumnType("numeric(15,2)");
            b.Property(s => s.NetAmount).HasColumnName("net_amount").HasColumnType("numeric(15,2)");
            b.Property(s => s.ChangeAmount).HasColumnName("change_amount").HasColumnType("numeric(15,2)");
            b.Property(s => s.StartedAt).HasColumnName("started_at");
            b.Property(s => s.CompletedAt).HasColumnName("completed_at");
            b.Property(s => s.CancelledAt).HasColumnName("cancelled_at");
            b.Property(s => s.CancellationReason).HasColumnName("cancellation_reason");
            b.Property(s => s.Tenders).HasColumnName("tenders").HasColumnType("jsonb");
            b.Property(s => s.ExchangeId).HasColumnName("exchange_id");
            b.HasIndex(s => new { s.TenantId, s.ExchangeId }).HasDatabaseName("sales_exchange_ix").HasFilter("exchange_id is not null");

            // The natural key (ADR-0016, C4): store + business date + register + the
            // register's sequence. A sale resent under a new idempotency key still cannot
            // be stored twice.
            b.HasIndex(s => new { s.TenantId, s.StoreId, s.BusinessDate, s.RegisterId, s.TranSeq })
                .IsUnique()
                .HasDatabaseName("sales_natural_key_uk");

            b.HasMany(s => s.Lines).WithOne()
                .HasForeignKey(l => new { l.TenantId, l.SaleId, l.BusinessDate })
                .HasPrincipalKey(s => new { s.TenantId, s.Id, s.BusinessDate });
            b.Navigation(s => s.Lines).AutoInclude();
        });

        // One row per store and business day; small, never partitioned.
        modelBuilder.Entity<DayAuditRow>(b =>
        {
            b.ToTable("day_audits");
            b.HasKey(a => new { a.TenantId, a.StoreId, a.BusinessDate });
            b.Property(a => a.TenantId).HasColumnName("tenant_id");
            b.Property(a => a.StoreId).HasColumnName("store_id");
            b.Property(a => a.BusinessDate).HasColumnName("business_date");
            b.Property(a => a.StoreCount).HasColumnName("store_count");
            b.Property(a => a.StoreTotal).HasColumnName("store_total").HasColumnType("numeric(15,2)");
            b.Property(a => a.CloudCount).HasColumnName("cloud_count");
            b.Property(a => a.CloudTotal).HasColumnName("cloud_total").HasColumnType("numeric(15,2)");
            b.Property(a => a.Status).HasColumnName("status").HasMaxLength(10);
            b.Property(a => a.Findings).HasColumnName("findings").HasColumnType("jsonb");
            b.Property(a => a.AuditedAt).HasColumnName("audited_at");
            b.HasIndex(a => new { a.TenantId, a.BusinessDate }).HasDatabaseName("day_audits_diverged_ix").HasFilter("status = 'diverged'");
            b.ToTable(t => t.HasCheckConstraint("day_audits_status_ck", "status in ('matched', 'diverged')"));
        });

        modelBuilder.Entity<SaleLineRow>(b =>
        {
            b.ToTable("sale_items");
            b.HasKey(l => new { l.TenantId, l.Id, l.BusinessDate });
            b.Property(l => l.TenantId).HasColumnName("tenant_id");
            b.Property(l => l.Id).HasColumnName("id");
            b.Property(l => l.BusinessDate).HasColumnName("business_date");
            b.Property(l => l.SaleId).HasColumnName("sale_id");
            b.Property(l => l.LineNumber).HasColumnName("line_number");
            b.Property(l => l.ProductCode).HasColumnName("product_code").HasMaxLength(64);
            b.Property(l => l.Quantity).HasColumnName("quantity").HasColumnType("numeric(15,4)");
            b.Property(l => l.UnitPrice).HasColumnName("unit_price").HasColumnType("numeric(21,10)");
            b.Property(l => l.LineDiscount).HasColumnName("line_discount").HasColumnType("numeric(15,2)");
            b.Property(l => l.AllocatedDiscount).HasColumnName("allocated_discount").HasColumnType("numeric(15,2)");
            b.Property(l => l.NetAmount).HasColumnName("net_amount").HasColumnType("numeric(15,2)");
            b.Property(l => l.Cancelled).HasColumnName("cancelled");
            b.Property(l => l.CancellationReason).HasColumnName("cancellation_reason");
            b.Property(l => l.PricingContext).HasColumnName("pricing_context").HasColumnType("jsonb");
            b.HasIndex(l => new { l.TenantId, l.SaleId, l.LineNumber, l.BusinessDate }).IsUnique().HasDatabaseName("sale_items_line_uk");
        });
    }
}

internal sealed class SaleRow
{
    public Guid TenantId { get; set; }

    public Guid Id { get; set; }

    public DateOnly BusinessDate { get; set; }

    public Guid StoreId { get; set; }

    public string RegisterId { get; set; } = string.Empty;

    public long TranSeq { get; set; }

    public Guid SessionId { get; set; }

    public Guid OperatorId { get; set; }

    public string Status { get; set; } = string.Empty;

    public string Currency { get; set; } = string.Empty;

    public decimal GrossAmount { get; set; }

    public decimal DiscountAmount { get; set; }

    public decimal SaleDiscount { get; set; }

    public decimal NetAmount { get; set; }

    public decimal ChangeAmount { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset? CancelledAt { get; set; }

    public string? CancellationReason { get; set; }

    public string Tenders { get; set; } = "[]";

    public Guid? ExchangeId { get; set; }

    public List<SaleLineRow> Lines { get; set; } = [];
}

internal sealed class SaleLineRow
{
    public Guid TenantId { get; set; }

    public Guid Id { get; set; }

    public DateOnly BusinessDate { get; set; }

    public Guid SaleId { get; set; }

    public int LineNumber { get; set; }

    public string ProductCode { get; set; } = string.Empty;

    public decimal Quantity { get; set; }

    public decimal UnitPrice { get; set; }

    public decimal LineDiscount { get; set; }

    public decimal AllocatedDiscount { get; set; }

    public decimal NetAmount { get; set; }

    public bool Cancelled { get; set; }

    public string? CancellationReason { get; set; }

    /// <summary>Why the line costs what it costs (ADR-0009), as JSON.</summary>
    public string? PricingContext { get; set; }
}

internal sealed class DayAuditRow
{
    public Guid TenantId { get; set; }

    public Guid StoreId { get; set; }

    public DateOnly BusinessDate { get; set; }

    public int StoreCount { get; set; }

    public decimal StoreTotal { get; set; }

    public int CloudCount { get; set; }

    public decimal CloudTotal { get; set; }

    public string Status { get; set; } = string.Empty;

    public string Findings { get; set; } = "[]";

    public DateTimeOffset AuditedAt { get; set; }
}
