using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using ProjectMonitor.Core.Projects;

namespace ProjectMonitor.Features.PageMonitoring.Domain;

// Page Monitoring owns the "page_monitoring" schema. History is never cascade-deleted.

internal sealed class MonitoredPageConfig : IEntityTypeConfiguration<MonitoredPage>
{
    public void Configure(EntityTypeBuilder<MonitoredPage> e)
    {
        e.ToTable("pages", "page_monitoring");
        e.HasIndex(p => new { p.ProjectId, p.Url }).IsUnique();
        e.Property(p => p.Url).HasMaxLength(2048);
        e.Property(p => p.ExpectedText).HasMaxLength(500);
        e.HasOne<Project>().WithMany().HasForeignKey(p => p.ProjectId).OnDelete(DeleteBehavior.Restrict);
        e.HasMany(p => p.Referrers).WithOne().HasForeignKey(r => r.PageId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PageReferrerConfig : IEntityTypeConfiguration<PageReferrer>
{
    public void Configure(EntityTypeBuilder<PageReferrer> e)
    {
        e.ToTable("page_referrers", "page_monitoring");
        e.HasKey(r => new { r.PageId, r.ReferrerUrl });
        e.Property(r => r.ReferrerUrl).HasMaxLength(2048);
    }
}

internal sealed class PageObservationConfig : IEntityTypeConfiguration<PageObservation>
{
    public void Configure(EntityTypeBuilder<PageObservation> e)
    {
        e.ToTable("observations", "page_monitoring");
        e.HasIndex(o => o.RunId).IsUnique();
        e.HasIndex(o => new { o.PageId, o.At });
        e.HasIndex(o => new { o.ProjectId, o.At });
        e.Property(o => o.RedirectTo).HasMaxLength(2048);
        e.Property(o => o.ProbeId).HasMaxLength(100);
        e.Property(o => o.Error).HasMaxLength(500);
        e.HasOne<MonitoredPage>().WithMany().HasForeignKey(o => o.PageId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PageScheduleSegmentConfig : IEntityTypeConfiguration<PageScheduleSegment>
{
    public void Configure(EntityTypeBuilder<PageScheduleSegment> e)
    {
        e.ToTable("schedule_segments", "page_monitoring");
        e.HasIndex(s => new { s.PageId, s.EffectiveFrom });
        e.HasOne<MonitoredPage>().WithMany().HasForeignKey(s => s.PageId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class DiscoveryRunConfig : IEntityTypeConfiguration<DiscoveryRun>
{
    public void Configure(EntityTypeBuilder<DiscoveryRun> e)
    {
        e.ToTable("discovery_runs", "page_monitoring");
        e.HasIndex(r => new { r.ProjectId, r.StartedAt });
        e.HasOne<Project>().WithMany().HasForeignKey(r => r.ProjectId).OnDelete(DeleteBehavior.Restrict);
    }
}
