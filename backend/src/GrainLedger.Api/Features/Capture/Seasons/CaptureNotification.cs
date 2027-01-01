using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

public sealed class CaptureNotification
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid RecipientUserId { get; set; }
    public Guid PlotSeasonId { get; set; }
    public Guid SourceMilestoneId { get; set; }
    public required string Kind { get; set; }
    public required string Message { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}

internal static class CaptureNotificationModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<CaptureNotification>(b =>
        {
            b.ToTable("capture_notifications");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            b.Property(x => x.CompanyId).HasColumnName("company_id");
            b.Property(x => x.RecipientUserId).HasColumnName("recipient_user_id");
            b.Property(x => x.PlotSeasonId).HasColumnName("plot_season_id");
            b.Property(x => x.SourceMilestoneId).HasColumnName("source_milestone_id");
            b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(40).IsRequired();
            b.Property(x => x.Message).HasColumnName("message").HasMaxLength(500).IsRequired();
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
            b.Property(x => x.ReadAt).HasColumnName("read_at");
            b.HasOne<GrainLedger.Api.Features.Identity.User>().WithMany().HasForeignKey(x => x.RecipientUserId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne<PlotSeason>().WithMany().HasForeignKey(x => x.PlotSeasonId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasOne<CropMilestone>().WithMany().HasForeignKey(x => x.SourceMilestoneId)
                .OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.RecipientUserId, x.SourceMilestoneId }).IsUnique()
                .HasDatabaseName("capture_ux_notifications_recipient_milestone");
            b.HasIndex(x => new { x.RecipientUserId, x.CreatedAt })
                .HasDatabaseName("capture_ix_notifications_recipient_created");
        });
    }
}
