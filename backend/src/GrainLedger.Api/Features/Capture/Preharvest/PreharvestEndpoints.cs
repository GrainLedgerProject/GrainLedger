using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GrainLedger.Api.Features.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

public sealed record PreharvestReviewRequest(Guid PlotSeasonId, Guid MarketId, DateOnly HarvestOn,
    bool ApplicationHistoryComplete, bool UseConditionsChecked, bool BuyerRequirementsChecked,
    bool NoSpraysConfirmed, bool DisqualifyingConflict, string? EvidenceRef, string? Reason);
public sealed record PreharvestReviewResponse(Guid Id, Guid PlotSeasonId, Guid MarketId, DateOnly HarvestOn,
    string Status, int SprayCount, int PendingFarmerSubmissionCount, string EvidenceRef, string Reason,
    DateTimeOffset ReviewedAt, Guid ReviewedBy, int IncompleteSprayItemCount);
public sealed record PreharvestPolicyRequest(bool RequireReviewForProcurement, int ExpectedVersion);
public sealed record PreharvestPolicyResponse(bool RequireReviewForProcurement, int Version, DateTimeOffset? UpdatedAt);

public static class PreharvestEndpoints
{
    private const string Eligible = "ELIGIBLE_FOR_SAMPLING";
    private const string ReviewRequired = "REVIEW_REQUIRED";
    private const string Ineligible = "INELIGIBLE";

    public static IEndpointRouteBuilder MapPreharvestEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/preharvest").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Preharvest screening");
        group.MapGet("/policy", GetPolicyAsync);
        group.MapPut("/policy", PutPolicyAsync);
        group.MapGet("/reviews", ListAsync);
        group.MapPost("/reviews", CreateAsync);
        return endpoints;
    }

    private static async Task<(Guid CompanyId, Guid ActorId, string Role)?> ActorAsync(
        ClaimsPrincipal principal, ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var companyId = await CaptureActor.GetCustomerCompanyAsync(principal, db, ct);
        if (companyId is null || !await access.CanAccessOrganizationAsync(companyId.Value, ct)) return null;
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId)) return null;
        var role = await db.Users.AsNoTracking().Where(x => x.Id == actorId && x.OrganizationId == companyId && x.IsActive)
            .Select(x => x.Role).SingleOrDefaultAsync(ct);
        return role is null ? null : (companyId.Value, actorId, role);
    }

    private static async Task<IResult> GetPolicyAsync(ClaimsPrincipal principal, ICurrentAccess access,
        AppDbContext db, CancellationToken ct)
    {
        var actor = await ActorAsync(principal, access, db, ct);
        if (actor is null || actor.Value.Role is not (Roles.CustomerManager or Roles.PurchasingStaff)) return Results.Forbid();
        var policy = await db.PreharvestPolicies.AsNoTracking().SingleOrDefaultAsync(x => x.CompanyId == actor.Value.CompanyId, ct);
        return Results.Ok(new PreharvestPolicyResponse(policy?.RequireReviewForProcurement ?? false,
            policy?.Version ?? 0, policy?.UpdatedAt));
    }

    private static async Task<IResult> PutPolicyAsync(PreharvestPolicyRequest request, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var actor = await ActorAsync(principal, access, db, ct);
        if (actor is null || actor.Value.Role != Roles.CustomerManager) return Results.Forbid();
        if (request.ExpectedVersion < 0) return Validation("expectedVersion", "Provide a non-negative policy version.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var policy = await db.PreharvestPolicies.SingleOrDefaultAsync(x => x.CompanyId == actor.Value.CompanyId, ct);
        if ((policy?.Version ?? 0) != request.ExpectedVersion)
            return Problem(412, "PREHARVEST_POLICY_STALE", "Reload the screening policy before changing it.");
        if (policy is null)
        {
            policy = new PreharvestPolicy { CompanyId = actor.Value.CompanyId, Version = 1,
                RequireReviewForProcurement = request.RequireReviewForProcurement,
                UpdatedBy = actor.Value.ActorId, UpdatedAt = clock.GetUtcNow() };
            db.PreharvestPolicies.Add(policy);
        }
        else
        {
            policy.RequireReviewForProcurement = request.RequireReviewForProcurement;
            policy.Version++;
            policy.UpdatedBy = actor.Value.ActorId;
            policy.UpdatedAt = clock.GetUtcNow();
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new PreharvestPolicyResponse(policy.RequireReviewForProcurement, policy.Version, policy.UpdatedAt));
    }

    private static async Task<IResult> ListAsync(Guid? plotSeasonId, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var actor = await ActorAsync(principal, access, db, ct);
        if (actor is null || actor.Value.Role is not (Roles.CustomerManager or Roles.PurchasingStaff)) return Results.Forbid();
        if (plotSeasonId is null || plotSeasonId == Guid.Empty)
            return Validation("plotSeasonId", "Select a plot-season.");
        var rows = await db.PreharvestReviews.AsNoTracking().Where(x => x.CompanyId == actor.Value.CompanyId &&
                x.PlotSeasonId == plotSeasonId).OrderByDescending(x => x.ReviewedAt).ThenBy(x => x.Id)
            .Take(50).ToArrayAsync(ct);
        return Results.Ok(new { items = rows.Select(ToResponse).ToArray() });
    }

    private static async Task<IResult> CreateAsync(PreharvestReviewRequest request, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var actor = await ActorAsync(principal, access, db, ct);
        if (actor is null || actor.Value.Role is not (Roles.CustomerManager or Roles.PurchasingStaff)) return Results.Forbid();
        if (request.PlotSeasonId == Guid.Empty || request.MarketId == Guid.Empty || request.HarvestOn == default)
            return Validation("review", "Select a plot-season, destination market and harvest date.");
        var evidence = request.EvidenceRef?.Trim();
        var reason = request.Reason?.Trim();
        if (evidence is null or { Length: 0 or > 1000 } || reason is null or { Length: 0 or > 2000 })
            return Validation("review", "Provide a source reference and a reason for the screening decision.");
        var season = await (from ps in db.PlotSeasons.AsNoTracking()
            join crop in db.CropSeasons.AsNoTracking() on new { ps.CompanyId, Id = ps.SeasonId }
                equals new { crop.CompanyId, crop.Id }
            where ps.CompanyId == actor.Value.CompanyId && ps.Id == request.PlotSeasonId
            select new { crop.StartsOn, crop.EndsOn }).SingleOrDefaultAsync(ct);
        if (season is null) return Problem(404, "PLOT_SEASON_NOT_FOUND", "Plot-season not found.");
        if (request.HarvestOn < season.StartsOn || request.HarvestOn > season.EndsOn)
            return Validation("harvestOn", "Harvest date must fall within the crop season.");
        if (!await db.Markets.AsNoTracking().AnyAsync(x => x.Id == request.MarketId, ct))
            return Validation("marketId", "Destination market not found.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var facts = await FactsAsync(db, actor.Value.CompanyId, request.PlotSeasonId, ct);
        var status = request.DisqualifyingConflict ? Ineligible :
            request.ApplicationHistoryComplete && request.UseConditionsChecked &&
            request.BuyerRequirementsChecked && (facts.SprayCount > 0 || request.NoSpraysConfirmed) &&
            facts.PendingFarmerSubmissionCount == 0 && facts.IncompleteSprayItemCount == 0 &&
            !facts.HasSprayAfter(request.HarvestOn) ? Eligible : ReviewRequired;
        var snapshot = JsonSerializer.Serialize(new { request.PlotSeasonId, request.MarketId,
            request.HarvestOn, request.ApplicationHistoryComplete, request.UseConditionsChecked,
            request.BuyerRequirementsChecked, request.NoSpraysConfirmed, request.DisqualifyingConflict,
            evidenceRef = evidence, reason, facts.SprayCount, facts.PendingFarmerSubmissionCount,
            facts.IncompleteSprayItemCount,
            SprayAfterHarvest = facts.HasSprayAfter(request.HarvestOn), facts.Fingerprint });
        var row = new PreharvestReview { Id = Guid.NewGuid(), CompanyId = actor.Value.CompanyId,
            PlotSeasonId = request.PlotSeasonId, MarketId = request.MarketId, HarvestOn = request.HarvestOn,
            Status = status, EvidenceRef = evidence, Reason = reason, SprayFingerprint = facts.Fingerprint,
            Snapshot = snapshot, ReviewedBy = actor.Value.ActorId, ReviewedAt = clock.GetUtcNow() };
        db.PreharvestReviews.Add(row);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Created($"/api/preharvest/reviews?plotSeasonId={row.PlotSeasonId}", ToResponse(row));
    }

    internal static async Task<PreharvestFacts> FactsAsync(AppDbContext db, Guid companyId,
        Guid plotSeasonId, CancellationToken ct)
    {
        var sprays = await db.SprayDeclarations.AsNoTracking().Where(x => x.CompanyId == companyId &&
                x.PlotSeasonId == plotSeasonId).OrderBy(x => x.AppliedOn).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.AppliedOn, x.RecordedAt, x.TreatedAreaHa }).ToArrayAsync(ct);
        var sprayIds = sprays.Select(x => x.Id).ToArray();
        var items = await db.SprayItems.AsNoTracking().Where(x => x.CompanyId == companyId &&
                sprayIds.Contains(x.DeclarationId)).OrderBy(x => x.DeclarationId).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.DeclarationId, x.ProductName, x.SubstanceId, x.AppliedAmount,
                x.AppliedUnit, x.LabelConcentration, x.LabelConcentrationUnit }).ToArrayAsync(ct);
        var submissions = await (from submission in db.Set<FarmerSpraySubmission>().AsNoTracking()
            join assignment in db.Set<FarmerPlotSeasonAssignment>().AsNoTracking()
                on submission.AssignmentId equals assignment.Id
            where submission.CompanyId == companyId && assignment.CompanyId == companyId &&
                assignment.PlotSeasonId == plotSeasonId
            orderby submission.Id
            select new { submission.Id, submission.Status, submission.RevisionNo,
                submission.UpdatedAt }).ToArrayAsync(ct);
        var canonical = JsonSerializer.Serialize(new { sprays, items, submissions });
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var pending = submissions.Count(x => x.Status is "DRAFT" or "SUBMITTED" or "NEEDS_INFORMATION");
        var incomplete = items.Count(x => x.SubstanceId is null || x.AppliedAmount is null ||
            x.AppliedUnit is null || sprays.First(s => s.Id == x.DeclarationId).TreatedAreaHa is null);
        return new PreharvestFacts(fingerprint, sprays.Length, pending, incomplete,
            sprays.Select(x => x.AppliedOn).ToArray());
    }

    internal sealed record PreharvestFacts(string Fingerprint, int SprayCount,
        int PendingFarmerSubmissionCount, int IncompleteSprayItemCount, IReadOnlyList<DateOnly> SprayDates)
    {
        public bool HasSprayAfter(DateOnly harvestOn) => SprayDates.Any(x => x > harvestOn);
    }

    private static PreharvestReviewResponse ToResponse(PreharvestReview row)
    {
        using var doc = JsonDocument.Parse(row.Snapshot);
        var facts = doc.RootElement;
        return new PreharvestReviewResponse(row.Id, row.PlotSeasonId, row.MarketId, row.HarvestOn,
            row.Status, facts.GetProperty("SprayCount").GetInt32(),
            facts.GetProperty("PendingFarmerSubmissionCount").GetInt32(), row.EvidenceRef, row.Reason,
            row.ReviewedAt, row.ReviewedBy,
            facts.TryGetProperty("IncompleteSprayItemCount", out var incomplete) ? incomplete.GetInt32() : 0);
    }

    private static IResult Problem(int status, string code, string title) => Results.Problem(statusCode: status,
        title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
    private static IResult Validation(string key, string message) => Results.ValidationProblem(
        new Dictionary<string, string[]> { [key] = [message] });
}
