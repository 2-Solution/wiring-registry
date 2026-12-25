using Microsoft.EntityFrameworkCore;
using Wiring.Registry.Models;
using Wiring.Registry.Services;

namespace Wiring.Registry.Data;

/// <summary>EF Core context; SQLite in container deployments.</summary>
public sealed class RegistryDbContext(DbContextOptions<RegistryDbContext> options) : DbContext(options)
{
    public DbSet<Installation> Installations => Set<Installation>();

    public DbSet<Subscription> Subscriptions => Set<Subscription>();

    public DbSet<PendingEvent> Events => Set<PendingEvent>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<Installation>(e =>
        {
            e.HasIndex(i => new { i.AppId, i.Instance }).IsUnique();
            e.HasIndex(i => i.AppId);
            e.HasIndex(i => i.ApiToken).IsUnique();
            e.Property(i => i.AppId).IsRequired();
            e.Property(i => i.ApiToken).IsRequired();
            // Manifest serialized as JSON document.
            e.Property(i => i.Manifest).HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v, ManifestJson.Write),
                v => System.Text.Json.JsonSerializer.Deserialize<AppManifest>(v, ManifestJson.Read)!);
            e.Property(i => i.Baseline).HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
                v => System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(v)!);
            e.Property(i => i.Status).HasConversion<string>();
        });

        mb.Entity<Subscription>(e =>
        {
            e.HasIndex(s => new { s.SubscriberId, s.ProviderApp, s.Service }).IsUnique();
            e.HasOne(s => s.Subscriber)
                .WithMany()
                .HasForeignKey(s => s.SubscriberId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        mb.Entity<PendingEvent>(e =>
        {
            e.HasIndex(ev => new { ev.InstallationId, ev.Delivered });
            e.HasOne(ev => ev.Installation)
                .WithMany()
                .HasForeignKey(ev => ev.InstallationId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
