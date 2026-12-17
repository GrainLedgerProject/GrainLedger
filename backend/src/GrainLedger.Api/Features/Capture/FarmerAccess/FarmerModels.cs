using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

public sealed class FarmerAccessLink
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid FarmerId { get; set; }
    public Guid UserId { get; set; }
    public string Status { get; set; } = "ACTIVE";
    public int Version { get; set; } = 1;
    public Guid GrantedBy { get; set; }
    public DateTimeOffset GrantedAt { get; set; }
}
public sealed class FarmerAccessInvitation
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid FarmerId { get; set; }
    public required string Email { get; set; }
    public required string TokenHash { get; set; }
    public string Status { get; set; } = "PENDING";
    public Guid InvitedBy { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Guid? AcceptedBy { get; set; }
    public Guid? LinkId { get; set; }
}
public sealed class FarmerPlotSeasonAssignment
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid AccessLinkId { get; set; }
    public Guid PlotSeasonId { get; set; }
    public DateOnly StartsOn { get; set; }
    public DateOnly EndsOn { get; set; }
    public string Status { get; set; } = "ACTIVE";
    public int Version { get; set; } = 1;
    public Guid AssignedBy { get; set; }
    public DateTimeOffset AssignedAt { get; set; }
}
public sealed class FarmerSpraySubmission
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid AssignmentId { get; set; }
    public Guid FarmerUserId { get; set; }
    public string Status { get; set; } = "DRAFT";
    public int Version { get; set; } = 1;
    public int RevisionNo { get; set; } = 1;
    public required string Payload { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Guid? OfficialDeclarationId { get; set; }
}
public sealed class FarmerSprayRevision
{
    public Guid SubmissionId { get; set; }
    public int RevisionNo { get; set; }
    public Guid CompanyId { get; set; }
    public required string Payload { get; set; }
    public Guid RecordedBy { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}
public sealed class FarmerSprayReviewEvent
{
    public Guid Id { get; set; }
    public Guid SubmissionId { get; set; }
    public Guid CompanyId { get; set; }
    public int RevisionNo { get; set; }
    public required string Action { get; set; }
    public string? Reason { get; set; }
    public Guid ActorId { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public Guid? DeclarationId { get; set; }
}
public sealed class FarmerSprayCorrectionRequest
{
    public Guid Id { get; set; }
    public Guid CompanyId { get; set; }
    public Guid FarmerUserId { get; set; }
    public Guid SubmissionId { get; set; }
    public Guid OfficialDeclarationId { get; set; }
    public required string Reason { get; set; }
    public string Status { get; set; } = "PENDING";
    public DateTimeOffset RecordedAt { get; set; }
}

public static class FarmerPersistence
{
    public static void Configure(ModelBuilder model)
    {
        Configure<FarmerAccessLink>(model, "capture_farmer_access_links");
        Configure<FarmerAccessInvitation>(model, "capture_farmer_access_invitations");
        Configure<FarmerPlotSeasonAssignment>(model, "capture_farmer_plot_season_assignments");
        Configure<FarmerSpraySubmission>(model, "capture_farmer_spray_submissions");
        Configure<FarmerSprayRevision>(model, "capture_farmer_spray_submission_revisions", false);
        Configure<FarmerSprayReviewEvent>(model, "capture_farmer_spray_review_events");
        Configure<FarmerSprayCorrectionRequest>(model, "capture_farmer_spray_correction_requests");
        model.Entity<FarmerSprayRevision>().HasKey(x => new { x.SubmissionId, x.RevisionNo });
        model.Entity<FarmerSpraySubmission>().Property(x => x.Payload).HasColumnType("jsonb");
        model.Entity<FarmerSprayRevision>().Property(x => x.Payload).HasColumnType("jsonb");
        model.Entity<FarmerAccessLink>().Property(x => x.Version).IsConcurrencyToken();
        model.Entity<FarmerPlotSeasonAssignment>().Property(x => x.Version).IsConcurrencyToken();
        model.Entity<FarmerSpraySubmission>().Property(x => x.Version).IsConcurrencyToken();
    }
    private static void Configure<T>(ModelBuilder model, string table, bool key = true) where T : class
    {
        var b = model.Entity<T>(); b.ToTable(table);
        if (key) b.HasKey("Id");
        foreach (var property in b.Metadata.GetProperties())
            property.SetColumnName(System.Text.RegularExpressions.Regex.Replace(property.Name, "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant());
    }
}
