using Microsoft.EntityFrameworkCore;

namespace RetailFlow.Platform.Persistence;

/// <summary>
/// The <c>shared</c> schema: what belongs to no single module. Today only the
/// idempotency keys (ADR-0004). Replaces the platform-wide DbContext that used to sit
/// here - every module has its own context and schema (ADR-0001), and this one is no
/// exception.
/// </summary>
public sealed class SharedDbContext(DbContextOptions<SharedDbContext> options) : DbContext(options)
{
    public const string Schema = "shared";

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

        modelBuilder.Entity<IdempotencyRecord>(b =>
        {
            // Not partitioned, on purpose. A partitioned table must carry the partition
            // key in its primary key, and (tenant, key, created_at) would accept the same
            // key twice - the one thing this table exists to refuse. Seven days of keys
            // is small; expiry is a batched DELETE by expires_at.
            b.ToTable("idempotency_keys", t => t.HasCheckConstraint("idempotency_status_ck", "status in ('in_flight', 'completed')"));
            b.HasKey(r => new { r.TenantId, r.Key });
            b.Property(r => r.TenantId).HasColumnName("tenant_id");
            b.Property(r => r.Key).HasColumnName("key");
            b.Property(r => r.Endpoint).HasColumnName("endpoint");
            b.Property(r => r.RequestHash).HasColumnName("request_hash");
            b.Property(r => r.Status).HasColumnName("status");
            b.Property(r => r.ResponseCode).HasColumnName("response_code");
            // text, not jsonb: a replay must be byte-identical, and jsonb reorders keys.
            b.Property(r => r.ResponseBody).HasColumnName("response_body");
            b.Property(r => r.CreatedAt).HasColumnName("created_at");
            b.Property(r => r.ExpiresAt).HasColumnName("expires_at");
            b.HasIndex(r => r.ExpiresAt).HasDatabaseName("idempotency_expires_ix");
        });
    }
}

/// <summary>A row of <c>shared.idempotency_keys</c>. Written by raw SQL; mapped for the migration.</summary>
public sealed class IdempotencyRecord
{
    public Guid TenantId { get; set; }

    public Guid Key { get; set; }

    public string Endpoint { get; set; } = string.Empty;

#pragma warning disable CA1819 // a bytea column; EF maps it as an array
    public byte[] RequestHash { get; set; } = [];
#pragma warning restore CA1819

    public string Status { get; set; } = "in_flight";

    public int? ResponseCode { get; set; }

    public string? ResponseBody { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }
}
