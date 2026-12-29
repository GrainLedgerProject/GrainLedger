namespace GrainLedger.Api.Features.Capture;

public sealed class SprayDeclaration
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid PlotSeasonId { get; set; }
    public DateOnly AppliedOn { get; set; }
    public Guid RecordedBy { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public string? EvidenceRef { get; set; }
    public decimal? TreatedAreaHa { get; set; }
    public Guid? SupersedesDeclarationId { get; set; }
}

public sealed class SprayItem
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid DeclarationId { get; set; }
    public string? ProductName { get; set; }
    public Guid? SubstanceId { get; set; }
    public decimal? AppliedAmount { get; set; }
    public string? AppliedUnit { get; set; }
    public decimal? LabelConcentration { get; set; }
    public string? LabelConcentrationUnit { get; set; }
    // Legacy rate values remain readable; new declarations record the actual amount separately.
    public decimal? Rate { get; set; }
    public string? RateUnit { get; set; }
}

public sealed class SprayItemIngredient
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid SprayItemId { get; set; }
    public Guid SubstanceId { get; set; }
    public decimal? LabelConcentration { get; set; }
    public string? LabelConcentrationUnit { get; set; }
}
