using System.Text;
using Microsoft.EntityFrameworkCore;

namespace Weir.Gateway.Data;

public sealed class WeirDbContext(DbContextOptions<WeirDbContext> options) : DbContext(options)
{
    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<DailyUsage> DailyUsage => Set<DailyUsage>();

    public DbSet<RequestLog> RequestLog => Set<RequestLog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Tenant>(tenant =>
        {
            tenant.ToTable("tenants", table =>
            {
                table.HasCheckConstraint("ck_tenants_daily_token_limit_positive", "daily_token_limit > 0");
                table.HasCheckConstraint("ck_tenants_rpm_limit_positive", "rpm_limit > 0");
                table.HasCheckConstraint("ck_tenants_key_hash_is_sha256", "octet_length(key_hash) = 32");
            });
            tenant.Property(t => t.Name).HasMaxLength(100);
            tenant.Property(t => t.KeyPrefix).HasMaxLength(8);
            tenant.HasIndex(t => t.Name).IsUnique();
            tenant.HasIndex(t => t.KeyHash).IsUnique();
        });

        modelBuilder.Entity<DailyUsage>(usage =>
        {
            usage.ToTable("daily_usage", table =>
            {
                table.HasCheckConstraint("ck_daily_usage_used_tokens_non_negative", "used_tokens >= 0");
                table.HasCheckConstraint("ck_daily_usage_reserved_tokens_non_negative", "reserved_tokens >= 0");
            });
            usage.HasKey(u => new { u.TenantId, u.Day });
            usage.HasOne<Tenant>().WithMany().HasForeignKey(u => u.TenantId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<RequestLog>(log =>
        {
            log.ToTable("request_log");
            log.Property(l => l.CostUsd).HasColumnType("numeric");
            log.Property(l => l.TraceId).HasMaxLength(32);
            log.Property(l => l.FinishReason).HasMaxLength(16);
            log.HasIndex(l => new { l.TenantId, l.CreatedAt });
            // The Console's request-id search (SPEC §14.4); always combined with a tenant filter.
            log.HasIndex(l => l.TraceId);
            log.HasOne<Tenant>().WithMany().HasForeignKey(l => l.TenantId).OnDelete(DeleteBehavior.Restrict);
        });

        UseSnakeCaseNames(modelBuilder);
    }

    /// <summary>
    /// Column and constraint names in snake_case, so the explicit budget SQL (SPEC §5.4) reads like plain PostgreSQL.
    /// </summary>
    private static void UseSnakeCaseNames(ModelBuilder modelBuilder)
    {
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }

            // Default names (PK_tenants, IX_tenants_key_hash, FK_…) are built from table and column names,
            // which are already snake_case at this point.
            foreach (var key in entity.GetKeys())
            {
                key.SetName(key.GetDefaultName()?.ToLowerInvariant());
            }

            foreach (var index in entity.GetIndexes())
            {
                index.SetDatabaseName(index.GetDefaultDatabaseName()?.ToLowerInvariant());
            }

            foreach (var foreignKey in entity.GetForeignKeys())
            {
                foreignKey.SetConstraintName(foreignKey.GetDefaultName()?.ToLowerInvariant());
            }
        }
    }

    private static string ToSnakeCase(string name)
    {
        var builder = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0)
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(name[i]));
        }

        return builder.ToString();
    }
}
