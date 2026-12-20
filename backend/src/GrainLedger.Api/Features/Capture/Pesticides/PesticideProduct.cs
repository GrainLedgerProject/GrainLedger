using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

// A product entry is a demo/reference label snapshot. It does not grant permission to spray.
public sealed class PesticideProduct
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid MarketId { get; set; }
    public required string Name { get; set; }
    public required string Category { get; set; }
    public required string SourceReference { get; set; }
    public bool IsArchived { get; set; }
    public int Version { get; set; } = 1;
    public Guid RecordedBy { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}

public sealed class PesticideProductIngredient
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid ProductId { get; set; }
    public Guid SubstanceId { get; set; }
    public decimal Concentration { get; set; }
    public required string ConcentrationUnit { get; set; }
}

public sealed class PesticideProductUse
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid ProductId { get; set; }
    public required string TargetPest { get; set; }
    public decimal MaxAmountPerHa { get; set; }
    public required string ProductUnit { get; set; }
    public int? PhiDays { get; set; }
    public bool PhiSimulated { get; set; }
}

internal static class PesticideProductModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<PesticideProduct>(b =>
        {
            b.ToTable("capture_pesticide_products");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CompanyId).HasColumnName("company_id");
            b.Property(x => x.MarketId).HasColumnName("market_id");
            b.Property(x => x.Name).HasColumnName("name").HasMaxLength(300);
            b.Property(x => x.Category).HasColumnName("category").HasMaxLength(50);
            b.Property(x => x.SourceReference).HasColumnName("source_reference").HasMaxLength(1000);
            b.Property(x => x.IsArchived).HasColumnName("is_archived");
            b.Property(x => x.Version).HasColumnName("version").IsConcurrencyToken();
            b.Property(x => x.RecordedBy).HasColumnName("recorded_by");
            b.Property(x => x.RecordedAt).HasColumnName("recorded_at");
            b.HasIndex(x => new { x.CompanyId, x.MarketId, x.Name }).IsUnique();
            b.HasOne<GrainLedger.Api.Features.Catalogs.Market>().WithMany().HasForeignKey(x => x.MarketId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<PesticideProductIngredient>(b =>
        {
            b.ToTable("capture_pesticide_product_ingredients");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CompanyId).HasColumnName("company_id");
            b.Property(x => x.ProductId).HasColumnName("product_id");
            b.Property(x => x.SubstanceId).HasColumnName("substance_id");
            b.Property(x => x.Concentration).HasColumnName("concentration").HasPrecision(20, 6);
            b.Property(x => x.ConcentrationUnit).HasColumnName("concentration_unit").HasMaxLength(8);
            b.HasIndex(x => new { x.ProductId, x.SubstanceId }).IsUnique();
            b.HasOne<PesticideProduct>().WithMany().HasForeignKey(x => x.ProductId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<GrainLedger.Api.Features.Catalogs.ActiveSubstance>().WithMany().HasForeignKey(x => x.SubstanceId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<PesticideProductUse>(b =>
        {
            b.ToTable("capture_pesticide_product_uses");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.CompanyId).HasColumnName("company_id");
            b.Property(x => x.ProductId).HasColumnName("product_id");
            b.Property(x => x.TargetPest).HasColumnName("target_pest").HasMaxLength(300);
            b.Property(x => x.MaxAmountPerHa).HasColumnName("max_amount_per_ha").HasPrecision(20, 6);
            b.Property(x => x.ProductUnit).HasColumnName("product_unit").HasMaxLength(4);
            b.Property(x => x.PhiDays).HasColumnName("phi_days");
            b.Property(x => x.PhiSimulated).HasColumnName("phi_simulated");
            b.HasIndex(x => new { x.ProductId, x.TargetPest }).IsUnique();
            b.HasOne<PesticideProduct>().WithMany().HasForeignKey(x => x.ProductId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
