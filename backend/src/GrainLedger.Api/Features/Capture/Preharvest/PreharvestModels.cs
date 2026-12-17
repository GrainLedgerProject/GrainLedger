using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

// A review qualifies a source for conditional registration and sampling. It is not an MRL result.
public sealed class PreharvestReview
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid PlotSeasonId { get; set; }
    public Guid MarketId { get; set; }
    public DateOnly HarvestOn { get; set; }
    public required string Status { get; set; }
    public required string EvidenceRef { get; set; }
    public required string Reason { get; set; }
    public required string SprayFingerprint { get; set; }
    public required string Snapshot { get; set; }
    public Guid ReviewedBy { get; set; }
    public DateTimeOffset ReviewedAt { get; set; }
}

public sealed class PreharvestPolicy
{
    public Guid CompanyId { get; set; }
    public bool RequireReviewForProcurement { get; set; }
    public int Version { get; set; }
    public Guid UpdatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal static class PreharvestModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<PreharvestReview>(b =>
        {
            b.ToTable("capture_preharvest_reviews");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CompanyId).HasColumnName("company_id");
            b.Property(x => x.PlotSeasonId).HasColumnName("plot_season_id");
            b.Property(x => x.MarketId).HasColumnName("market_id");
            b.Property(x => x.HarvestOn).HasColumnName("harvest_on").HasColumnType("date");
            b.Property(x => x.Status).HasColumnName("status").HasMaxLength(40);
            b.Property(x => x.EvidenceRef).HasColumnName("evidence_ref").HasMaxLength(1000);
            b.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(2000);
            b.Property(x => x.SprayFingerprint).HasColumnName("spray_fingerprint").HasMaxLength(64);
            b.Property(x => x.Snapshot).HasColumnName("snapshot").HasColumnType("jsonb");
            b.Property(x => x.ReviewedBy).HasColumnName("reviewed_by");
            b.Property(x => x.ReviewedAt).HasColumnName("reviewed_at");
            b.HasIndex(x => new { x.CompanyId, x.PlotSeasonId, x.ReviewedAt });
            b.HasIndex(x => new { x.CompanyId, x.Id }).IsUnique();
        });
        model.Entity<PreharvestPolicy>(b =>
        {
            b.ToTable("capture_preharvest_policies");
            b.HasKey(x => x.CompanyId);
            b.Property(x => x.CompanyId).HasColumnName("company_id");
            b.Property(x => x.RequireReviewForProcurement).HasColumnName("require_review_for_procurement");
            b.Property(x => x.Version).HasColumnName("version").IsConcurrencyToken();
            b.Property(x => x.UpdatedBy).HasColumnName("updated_by");
            b.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });
    }
}
