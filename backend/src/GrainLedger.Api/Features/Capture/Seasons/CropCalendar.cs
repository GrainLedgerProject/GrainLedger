using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

public sealed class CropMilestone
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid PlotSeasonId { get; set; }
    public required string Kind { get; set; }
    public int Revision { get; set; }
    public DateOnly Date { get; set; }
    public string? EvidenceRef { get; set; }
    public Guid RecordedBy { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}

internal static class CropCalendarModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<CropMilestone>(b =>
        {
            b.ToTable("capture_crop_milestones", t => t.HasCheckConstraint("capture_ck_crop_milestone_kind",
                "kind IN ('SOWN', 'PLANNED_HARVEST', 'HARVEST_REPORTED', 'PLANNED_PROCUREMENT', 'PROCUREMENT_PROPOSED', 'PROCUREMENT_COUNTERED', 'PROCUREMENT_CONFIRMED', 'PROCUREMENT_CANCELLED')"));
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            b.Property(x => x.CompanyId).HasColumnName("company_id");
            b.Property(x => x.PlotSeasonId).HasColumnName("plot_season_id");
            b.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(32).IsRequired();
            b.Property(x => x.Revision).HasColumnName("revision");
            b.Property(x => x.Date).HasColumnName("date").HasColumnType("date");
            b.Property(x => x.EvidenceRef).HasColumnName("evidence_ref").HasMaxLength(500);
            b.Property(x => x.RecordedBy).HasColumnName("recorded_by");
            b.Property(x => x.RecordedAt).HasColumnName("recorded_at");
            b.HasOne<PlotSeason>().WithMany().HasForeignKey(x => x.PlotSeasonId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(x => new { x.CompanyId, x.PlotSeasonId, x.Kind, x.Revision }).IsUnique()
                .HasDatabaseName("capture_ux_crop_milestones_revision");
        });
    }
}
