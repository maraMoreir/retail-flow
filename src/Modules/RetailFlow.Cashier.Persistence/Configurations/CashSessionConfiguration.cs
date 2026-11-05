using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using RetailFlow.Cashier.Persistence.Conversions;
using RetailFlow.SharedKernel.Identity;
using RetailFlow.SharedKernel.Payments;

namespace RetailFlow.Cashier.Persistence.Configurations;

internal sealed class CashSessionConfiguration : IEntityTypeConfiguration<CashSession>
{
    public void Configure(EntityTypeBuilder<CashSession> b)
    {
        b.ToTable("sessions", t =>
        {
            t.HasCheckConstraint("sessions_status_ck", "status in ('open', 'closing', 'closed', 'reconciled')");
            t.HasCheckConstraint("sessions_closed_ck", "(status in ('closed', 'reconciled')) = (closed_at is not null)");
        });

        // tenant_id first in every key (ADR-0014), so children inherit it through the FK.
        b.HasKey(s => new { s.Tenant, s.Id });

        b.Property(s => s.Tenant).HasColumnName("tenant_id").HasConversion(v => v.Value, v => TenantId.From(v));
        b.Property(s => s.Id).HasColumnName("id").HasConversion(v => v.Value, v => CashSessionId.From(v)).ValueGeneratedNever();
        b.Property(s => s.Store).HasColumnName("store_id").HasConversion(v => v.Value, v => StoreId.From(v));
        b.Property(s => s.Register).HasColumnName("register_id").HasConversion(v => v.Value, v => RegisterId.From(v));
        b.Property(s => s.OperatorId).HasColumnName("operator_id");
        b.Property(s => s.BusinessDate).HasColumnName("business_date").HasConversion(v => v.Value, v => BusinessDate.From(v));
        b.Property(s => s.Status).HasColumnName("status").HasConversion(Codes.Converter(Codes.Statuses));
        b.Property(s => s.OpenedAt).HasColumnName("opened_at");
        b.Property(s => s.ClosedAt).HasColumnName("closed_at");
        b.Property(s => s.AutoClosed).HasColumnName("auto_closed");
        b.Property(s => s.Justification).HasColumnName("justification");
        b.Property(s => s.CountedAt).HasColumnName("counted_at");

        b.OwnsOne(s => s.OpeningFloat, m =>
        {
            m.Property(x => x.Amount).HasColumnName("opening_float").HasColumnType("numeric(15,2)");
            m.Property(x => x.Currency).HasColumnName("currency").HasConversion<string>().HasMaxLength(3);
        });
        b.Navigation(s => s.OpeningFloat).IsRequired();

        // Private, never exposed: the blind count depends on it. See ExpectedByMethod.
        b.Property<Dictionary<PaymentMethod, decimal>>("_expected")
            .HasColumnName("expected_by_method")
            .HasColumnType("jsonb")
            .HasConversion(ExpectedByMethod.Converter, ExpectedByMethod.Comparer);

        // Optimistic concurrency on Postgres' xmin: offline sync and an online close racing
        // on the same session must not silently overwrite each other.
        b.Property<uint>("Version").IsRowVersion();

        b.OwnsMany(s => s.Movements, m =>
        {
            m.ToTable("movements", t =>
            {
                t.HasCheckConstraint("movements_kind_ck", "kind in ('withdrawal', 'supply')");
                t.HasCheckConstraint("movements_amount_ck", "amount > 0");
            });
            m.WithOwner().HasForeignKey("tenant_id", "session_id");
            m.Property<Guid>("id").ValueGeneratedOnAdd();
            m.HasKey("tenant_id", "id");
            m.Property(x => x.Kind).HasColumnName("kind").HasConversion(Codes.Converter(Codes.MovementKinds));
            m.OwnsOne(x => x.Amount, a =>
            {
                a.Property(x => x.Amount).HasColumnName("amount").HasColumnType("numeric(15,2)");
                a.Property(x => x.Currency).HasColumnName("currency").HasConversion<string>().HasMaxLength(3);
            });
            m.Navigation(x => x.Amount).IsRequired();
            m.Property(x => x.Reason).HasColumnName("reason");
            m.Property(x => x.AuthorizedBy).HasColumnName("authorized_by");
            m.Property(x => x.OccurredAt).HasColumnName("occurred_at");
        });
        b.Navigation(s => s.Movements).HasField("_movements").UsePropertyAccessMode(PropertyAccessMode.Field);

        b.OwnsMany(s => s.Counts, c =>
        {
            c.ToTable("closing_counts");
            c.WithOwner().HasForeignKey("tenant_id", "session_id");
            c.Property(x => x.Method).HasColumnName("payment_method").HasConversion(Codes.Converter(Codes.PaymentMethods));
            c.HasKey("tenant_id", "session_id", nameof(ClosingCount.Method));
            c.Property(x => x.Declared).HasColumnName("declared_amount").HasColumnType("numeric(15,2)");
            c.Property(x => x.Expected).HasColumnName("expected_amount").HasColumnType("numeric(15,2)");
            c.Ignore(x => x.Difference);
            c.Ignore(x => x.Balances);
        });
        b.Navigation(s => s.Counts).HasField("_counts").UsePropertyAccessMode(PropertyAccessMode.Field);

        b.Ignore(s => s.DomainEvents);

        // One active session per register: the cross-aggregate rule the aggregate itself
        // cannot see. Unique and filtered, so closed sessions do not count.
        b.HasIndex(s => new { s.Tenant, s.Store, s.Register })
            .HasDatabaseName("sessions_one_active_per_register_uk")
            .IsUnique()
            .HasFilter("status in ('open', 'closing')");
    }
}
