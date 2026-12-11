using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;
using RetailFlow.Platform.Persistence;
using RetailFlow.SharedKernel.Identity;

namespace RetailFlow.Payments.Persistence;

/// <summary>The <c>payments</c> schema (ADR-0001).</summary>
public sealed class PaymentsDbContext(DbContextOptions<PaymentsDbContext> options) : DbContext(options)
{
    public const string Schema = "payments";

    public DbSet<PaymentTransaction> Transactions => Set<PaymentTransaction>();

    private static readonly Dictionary<PaymentStatus, string> Statuses = new()
    {
        [PaymentStatus.Pending] = "pending",
        [PaymentStatus.Approved] = "approved",
        [PaymentStatus.Declined] = "declined",
        [PaymentStatus.Refunded] = "refunded",
        [PaymentStatus.RefundFailed] = "refund_failed",
    };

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

        modelBuilder.Entity<PaymentTransaction>(b =>
        {
            b.ToTable("transactions");
            b.HasKey(p => new { p.Tenant, p.Id, p.BusinessDate });
            b.Property(p => p.Tenant).HasColumnName("tenant_id").HasConversion(v => v.Value, v => TenantId.From(v));
            b.Property(p => p.Id).HasColumnName("id").HasConversion(v => v.Value, v => new PaymentTransactionId(v)).ValueGeneratedNever();
            b.Property(p => p.BusinessDate).HasColumnName("business_date").HasConversion(v => v.Value, v => BusinessDate.From(v));
            b.Property(p => p.SaleId).HasColumnName("sale_id");
            b.Property(p => p.ReturnId).HasColumnName("return_id");
            b.Property(p => p.Method).HasColumnName("method").HasConversion(StoredCodes.Converter(StoredCodes.PaymentMethods));
            b.Property(p => p.Status).HasColumnName("status").HasConversion(StoredCodes.Converter(Statuses));
            b.Property(p => p.Installments).HasColumnName("installments");
            b.Property(p => p.CreatedAt).HasColumnName("created_at");
            b.Property(p => p.RefundedAt).HasColumnName("refunded_at");
            b.Property(p => p.ResolvedBy).HasColumnName("resolved_by").HasMaxLength(120);
            b.Property(p => p.Resolution).HasColumnName("resolution").HasMaxLength(500);

            b.OwnsOne(p => p.Amount, m =>
            {
                m.Property(x => x.Amount).HasColumnName("amount").HasColumnType("numeric(15,2)");
                m.Property(x => x.Currency).HasColumnName("currency").HasConversion<string>().HasMaxLength(3);
            });
            b.Navigation(p => p.Amount).IsRequired();

            b.OwnsOne(p => p.Tef, t =>
            {
                t.Property(x => x.AcquirerNsu).HasColumnName("acquirer_nsu");
                t.Property(x => x.ConcentratorTransactionId).HasColumnName("tef_transaction_id");
                t.Property(x => x.AuthorizationCode).HasColumnName("authorization_code");
            });

            b.Ignore(p => p.DomainEvents);
            b.HasIndex(p => new { p.Tenant, p.SaleId }).HasDatabaseName("transactions_sale_ix").HasFilter("sale_id is not null");
        });
    }
}

public static class DependencyInjection
{
    public const string MigrationsHistoryTable = "__ef_migrations_history";

    public static IServiceCollection AddPaymentsPersistence(this IServiceCollection services, string connectionString)
    {
        services.AddDbContext<PaymentsDbContext>(db => db.UseNpgsql(connectionString, npgsql => npgsql
            .MigrationsHistoryTable(MigrationsHistoryTable, PaymentsDbContext.Schema)));
        return services;
    }
}

internal sealed class DesignTimeFactory : IDesignTimeDbContextFactory<PaymentsDbContext>
{
    public PaymentsDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<PaymentsDbContext>()
        .UseNpgsql("Host=localhost;Database=design_time",
            o => o.MigrationsHistoryTable(DependencyInjection.MigrationsHistoryTable, PaymentsDbContext.Schema))
        .Options);
}
