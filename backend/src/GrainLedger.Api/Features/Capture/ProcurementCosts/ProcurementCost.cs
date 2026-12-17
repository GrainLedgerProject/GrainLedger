using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

public sealed class ProcurementCostRecord
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid ProcurementId { get; set; }
    public Guid? ProcurementItemId { get; set; }
    public required string Category { get; set; }
    public required string Status { get; set; }
    public int CurrentRevision { get; set; }
}

public sealed class ProcurementCostRevision
{
    public Guid CostRecordId { get; set; }
    public int RevisionNo { get; set; }
    public Guid CompanyId { get; set; }
    public required string Action { get; set; }
    public required string Currency { get; set; }
    public decimal? QuantityBasisKg { get; set; }
    public decimal? UnitPricePerKg { get; set; }
    public decimal Amount { get; set; }
    public DateOnly OccurredOn { get; set; }
    public string? Description { get; set; }
    public string? EvidenceRef { get; set; }
    public string? Reason { get; set; }
    public Guid RecordedBy { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public Guid EventId { get; set; }
}

internal static class ProcurementCostsModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<ProcurementCostRecord>(b =>
        {
            b.ToTable("capture_procurement_cost_records"); b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CompanyId).HasColumnName("company_id");
            b.Property(x => x.ProcurementId).HasColumnName("procurement_id");
            b.Property(x => x.ProcurementItemId).HasColumnName("procurement_item_id");
            b.Property(x => x.Category).HasColumnName("category").HasMaxLength(16);
            b.Property(x => x.Status).HasColumnName("status").HasMaxLength(8);
            b.Property(x => x.CurrentRevision).HasColumnName("current_revision").IsConcurrencyToken();
            b.HasIndex(x => new { x.CompanyId, x.ProcurementId });
            b.HasIndex(x => x.ProcurementItemId).IsUnique().HasFilter("category = 'PURCHASE' AND status = 'ACTIVE'")
                .HasDatabaseName("capture_ux_cost_active_purchase");
        });
        model.Entity<ProcurementCostRevision>(b =>
        {
            b.ToTable("capture_procurement_cost_revisions"); b.HasKey(x => new { x.CostRecordId, x.RevisionNo });
            b.Property(x => x.CostRecordId).HasColumnName("cost_record_id");
            b.Property(x => x.RevisionNo).HasColumnName("revision_no");
            b.Property(x => x.CompanyId).HasColumnName("company_id");
            b.Property(x => x.Action).HasColumnName("action").HasMaxLength(8);
            b.Property(x => x.Currency).HasColumnName("currency").HasMaxLength(3);
            b.Property(x => x.QuantityBasisKg).HasColumnName("quantity_basis_kg").HasPrecision(20, 6);
            b.Property(x => x.UnitPricePerKg).HasColumnName("unit_price_per_kg").HasPrecision(20, 6);
            b.Property(x => x.Amount).HasColumnName("amount").HasPrecision(20, 0);
            b.Property(x => x.OccurredOn).HasColumnName("occurred_on");
            b.Property(x => x.Description).HasColumnName("description").HasMaxLength(2000);
            b.Property(x => x.EvidenceRef).HasColumnName("evidence_ref").HasMaxLength(500);
            b.Property(x => x.Reason).HasColumnName("reason").HasMaxLength(2000);
            b.Property(x => x.RecordedBy).HasColumnName("recorded_by");
            b.Property(x => x.RecordedAt).HasColumnName("recorded_at");
            b.Property(x => x.EventId).HasColumnName("event_id");
            b.HasIndex(x => x.EventId).IsUnique().HasDatabaseName("capture_ux_cost_revision_event");
            b.HasOne<ProcurementCostRecord>().WithMany().HasForeignKey(x => x.CostRecordId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne<CaptureBusinessEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
