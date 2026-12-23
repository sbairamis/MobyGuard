using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using MobyGuard.Database.Models;

namespace MobyGuard.Database.Context;

public class DatabaseContext(DbContextOptions<DatabaseContext> options) : DbContext(options)
{
    public DbSet<AuditLog> AuditLogs { get; set; }
    public DbSet<ImagePullCount> ImagePullCounts { get; set; }
    public DbSet<KnownClient> KnownClients { get; set; }
    public DbSet<PinnedRepository> PinnedRepositories { get; set; }
    public DbSet<RepositoryPermission> RepositoryPermissions { get; set; }
    public DbSet<RetentionPolicy> RetentionPolicies { get; set; }
    public DbSet<User> Users { get; set; }
    public DbSet<UserType> UserTypes { get; set; }
    public DbSet<WebhookSubscription> WebhookSubscriptions { get; set; }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        // Store and materialize all DateTime values as UTC.
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
    }

    private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        value => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc),
        value => DateTime.SpecifyKind(value, DateTimeKind.Utc));

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RepositoryPermission>(entity =>
        {
            entity.Property(permission => permission.RepositoryPattern)
                .UseCollation("NOCASE");

            entity.Property(permission => permission.UsernamePattern)
                .UseCollation("NOCASE");

            entity.HasOne(permission => permission.User)
                .WithMany()
                .HasForeignKey(permission => permission.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(permission => new { permission.UserId, permission.RepositoryPattern })
                .IsUnique()
                .HasFilter("\"UserId\" IS NOT NULL");

            entity.HasIndex(permission => new { permission.UsernamePattern, permission.RepositoryPattern })
                .IsUnique()
                .HasFilter("\"UsernamePattern\" IS NOT NULL");
        });

        modelBuilder.Entity<AuditLog>(entity =>
        {
            entity.HasIndex(log => log.CreatedAt);
            entity.HasIndex(log => log.Username);
            entity.HasIndex(log => log.Description);
            entity.HasIndex(log => log.Target);
            entity.HasIndex(log => log.ActorUserId);
            entity.HasIndex(log => log.TargetUserId);
        });

        modelBuilder.Entity<ImagePullCount>(entity =>
        {
            // Case-sensitive on purpose: OCI tags "Release" and "release" are different tags.
            entity.HasIndex(p => new { p.Repository, p.Reference }).IsUnique();
        });

        modelBuilder.Entity<KnownClient>(entity =>
        {
            entity.HasKey(c => new { c.UserId, c.Client });
            entity.HasIndex(c => c.LastSignInAt);
        });

        modelBuilder.Entity<PinnedRepository>(entity =>
        {
            // Repository names are lowercase in the registry, so an exact match is enough.
            entity.HasKey(p => new { p.UserId, p.Repository });
        });

        modelBuilder.Entity<RetentionPolicy>(entity =>
        {
            entity.Property(p => p.Name).UseCollation("NOCASE");
            entity.HasIndex(p => p.Name).IsUnique();
        });

        modelBuilder.Entity<WebhookSubscription>(entity =>
        {
            entity.Property(w => w.Name).UseCollation("NOCASE");
            entity.HasIndex(w => w.Name).IsUnique();
        });
    }
}
