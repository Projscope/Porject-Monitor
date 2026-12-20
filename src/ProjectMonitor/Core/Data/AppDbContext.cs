using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using ProjectMonitor.Core.Incidents;
using ProjectMonitor.Core.Notifications;
using ProjectMonitor.Core.Projects;
using ProjectMonitor.Core.Scheduling;
using ProjectMonitor.Core.Security;

namespace ProjectMonitor.Core.Data;

/// <summary>
/// The single DbContext. Core maps its tables into the "core" and "identity" schemas; each feature
/// module contributes <see cref="IEntityTypeConfiguration{T}"/> classes that map into its own schema.
/// </summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<AppUser>(options)
{
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectModule> ProjectModules => Set<ProjectModule>();
    public DbSet<ScheduledJob> Jobs => Set<ScheduledJob>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<IncidentResource> IncidentResources => Set<IncidentResource>();
    public DbSet<IncidentEvent> IncidentEvents => Set<IncidentEvent>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<AppUser>().ToTable("users", "identity");
        b.Entity<IdentityRole>().ToTable("roles", "identity");
        b.Entity<IdentityUserRole<string>>().ToTable("user_roles", "identity");
        b.Entity<IdentityUserClaim<string>>().ToTable("user_claims", "identity");
        b.Entity<IdentityUserLogin<string>>().ToTable("user_logins", "identity");
        b.Entity<IdentityUserToken<string>>().ToTable("user_tokens", "identity");
        b.Entity<IdentityRoleClaim<string>>().ToTable("role_claims", "identity");

        b.Entity<Project>(e =>
        {
            e.ToTable("projects", "core");
            e.HasIndex(p => p.Slug).IsUnique();
            e.Property(p => p.Name).HasMaxLength(200);
            e.Property(p => p.Slug).HasMaxLength(80);
            e.Property(p => p.BaseUrl).HasMaxLength(2000);
            e.ComplexProperty(p => p.Schedule);
            e.ComplexProperty(p => p.Crawl);
            e.ComplexProperty(p => p.Incidents);
        });

        b.Entity<ProjectModule>(e =>
        {
            e.ToTable("project_modules", "core");
            e.HasKey(m => new { m.ProjectId, m.Module });
            e.HasOne<Project>().WithMany().HasForeignKey(m => m.ProjectId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<ScheduledJob>(e =>
        {
            e.ToTable("jobs", "core");
            e.HasIndex(j => new { j.ProjectId, j.Module, j.CheckType, j.ResourceId }).IsUnique().AreNullsDistinct(false);
            e.HasIndex(j => j.DueAt);
            e.HasOne<Project>().WithMany().HasForeignKey(j => j.ProjectId).OnDelete(DeleteBehavior.Restrict);
        });

        b.HasSequence<int>("incident_number", "core");
        b.Entity<Incident>(e =>
        {
            e.ToTable("incidents", "core");
            e.Property(i => i.Number).HasDefaultValueSql("nextval('core.incident_number')");
            e.HasIndex(i => i.Number).IsUnique();
            e.HasIndex(i => new { i.ProjectId, i.CauseKey }).HasFilter("status <> 2").IsUnique();
            e.HasOne<Project>().WithMany().HasForeignKey(i => i.ProjectId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(i => i.Resources).WithOne().HasForeignKey(r => r.IncidentId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(i => i.Events).WithOne().HasForeignKey(r => r.IncidentId).OnDelete(DeleteBehavior.Restrict);
            e.Ignore(i => i.Code);
            e.Ignore(i => i.IsOpen);
        });
        b.Entity<IncidentResource>(e =>
        {
            e.ToTable("incident_resources", "core");
            e.HasKey(r => new { r.IncidentId, r.ResourceId });
        });
        b.Entity<IncidentEvent>(e => e.ToTable("incident_events", "core"));

        b.Entity<OutboxMessage>(e =>
        {
            e.ToTable("outbox", "core");
            e.HasIndex(o => o.DedupKey).IsUnique();
            e.HasIndex(o => new { o.SentAt, o.NextAttemptAt });
        });

        b.Entity<AuditEntry>(e =>
        {
            e.ToTable("audit", "core");
            e.HasIndex(a => a.At);
        });

        b.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
        ApplySnakeCaseColumns(b);
    }

    /// <summary>snake_case column names so hand-written SQL stays readable.</summary>
    private static void ApplySnakeCaseColumns(ModelBuilder b)
    {
        foreach (var entity in b.Model.GetEntityTypes())
        {
            foreach (var p in entity.GetProperties())
                p.SetColumnName(ToSnake(p.GetColumnName()));
            foreach (var cp in entity.GetComplexProperties())
                foreach (var p in cp.ComplexType.GetProperties())
                    p.SetColumnName(ToSnake(cp.Name) + "_" + ToSnake(p.Name));
        }
    }

    internal static string ToSnake(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && name[i - 1] != '_' && (char.IsLower(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1]))))
                    sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else sb.Append(c);
        }
        return sb.ToString();
    }
}
