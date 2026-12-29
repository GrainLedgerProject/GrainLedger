using System.Globalization;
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
    string? EvidenceRef, string? Reason, string? HarvestDateSource);
public sealed record PreharvestQuickCheckRequest(Guid PlotSeasonId, DateOnly? HarvestOn = null,
    string? EvidenceRef = null, string? Reason = null);
public sealed record PreharvestReviewResponse(Guid Id, Guid PlotSeasonId, Guid MarketId, DateOnly HarvestOn,
    string Status, string RecordedStatus, int SprayCount, int PendingFarmerSubmissionCount, string EvidenceRef, string Reason,
    DateTimeOffset ReviewedAt, Guid ReviewedBy, int IncompleteSprayItemCount, bool NoSpraysConfirmed,
    string[] Findings, string? HarvestDateSource);
public sealed record PreharvestUseRuleRequest(Guid MarketId, Guid SubstanceId, string ProductName,
    string ProductUnit, decimal MaxAmountPerHa, int MinimumDaysBeforeHarvest, string Decision,
    string SourceReference, DateOnly EffectiveFrom, DateOnly EffectiveTo);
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
        group.MapPost("/quick-check", QuickCheckAsync);
        group.MapGet("/use-rules", ListRulesAsync);
        group.MapPost("/use-rules", AddRuleAsync);
        return endpoints;
    }

    private static async Task<IResult> ListRulesAsync(Guid? marketId, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var actor = await ActorAsync(principal, access, db, ct);
        if (actor is null || actor.Value.Role is not (Roles.CustomerManager or Roles.PurchasingStaff)) return Results.Forbid();
        var rows = await db.PreharvestUseRules.AsNoTracking().Where(x => x.CompanyId == actor.Value.CompanyId &&
            (!marketId.HasValue || x.MarketId == marketId)).OrderByDescending(x => x.ReviewedAt).Take(200).ToArrayAsync(ct);
        return Results.Ok(new { items = rows });
    }

    private static async Task<IResult> AddRuleAsync(PreharvestUseRuleRequest request, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var actor = await ActorAsync(principal, access, db, ct);
        if (actor is null || actor.Value.Role != Roles.CustomerManager) return Results.Forbid();
        var product = request.ProductName?.Trim() ?? "";
        var source = request.SourceReference?.Trim() ?? "";
        var unit = request.ProductUnit?.Trim().ToUpperInvariant() ?? "";
        var decision = request.Decision?.Trim().ToUpperInvariant() ?? "";
        if (request.MarketId == Guid.Empty || request.SubstanceId == Guid.Empty || product.Length is < 1 or > 300 ||
            source.Length is < 1 or > 1000 || unit is not ("L" or "ML" or "KG" or "G") ||
            decision is not ("ALLOWED" or "PROHIBITED") || request.MaxAmountPerHa <= 0 ||
            request.MaxAmountPerHa > 1000000 || request.MinimumDaysBeforeHarvest is < 0 or > 3650 ||
            request.EffectiveFrom == default || request.EffectiveTo < request.EffectiveFrom)
            return Validation("rule", "Provide a reviewed product, market, substance, use limit, effective dates and source.");
        if (!await db.Markets.AnyAsync(x => x.Id == request.MarketId, ct) ||
            !await db.ActiveSubstances.AnyAsync(x => x.Id == request.SubstanceId, ct))
            return Validation("rule", "Market or substance does not exist.");
        var row = new PreharvestUseRule { Id = Guid.NewGuid(), CompanyId = actor.Value.CompanyId,
            MarketId = request.MarketId, SubstanceId = request.SubstanceId, ProductName = product,
            ProductUnit = unit, MaxAmountPerHa = request.MaxAmountPerHa,
            MinimumDaysBeforeHarvest = request.MinimumDaysBeforeHarvest, Decision = decision,
            SourceReference = source, EffectiveFrom = request.EffectiveFrom, EffectiveTo = request.EffectiveTo,
            ReviewedBy = actor.Value.ActorId, ReviewedAt = clock.GetUtcNow() };
        db.PreharvestUseRules.Add(row);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/preharvest/use-rules?marketId={row.MarketId}", row);
    }

    private static async Task<(Guid CompanyId, Guid ActorId, string Role)?> ActorAsync(
        ClaimsPrincipal principal, ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var actor = await access.GetActiveActorAsync(ct);
        if (actor is null || actor.OrganizationId is not { } companyId ||
            actor.OrganizationKind != OrganizationKind.Customer ||
            actor.Role is null || !Roles.All.ContainsKey(actor.Role)) return null;
        return (companyId, actor.Id, actor.Role);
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
        if (rows.Length == 0) return Results.Ok(new { items = Array.Empty<PreharvestReviewResponse>() });
        var facts = await FactsAsync(db, actor.Value.CompanyId, plotSeasonId.Value, ct);
        var currentMarketId = await db.PlotSeasons.AsNoTracking()
            .Where(x => x.CompanyId == actor.Value.CompanyId && x.Id == plotSeasonId.Value)
            .Select(x => x.TargetMarketId).SingleOrDefaultAsync(ct);
        var currentFarmerHarvest = await db.CropMilestones.AsNoTracking()
            .Where(x => x.CompanyId == actor.Value.CompanyId && x.PlotSeasonId == plotSeasonId.Value &&
                x.Kind == "HARVEST_REPORTED")
            .OrderByDescending(x => x.Revision).Select(x => new { x.Date, x.Revision }).FirstOrDefaultAsync(ct);
        var marketIds = rows.Select(x => x.MarketId).Distinct().ToArray();
        var rules = await db.PreharvestUseRules.AsNoTracking().Where(x => x.CompanyId == actor.Value.CompanyId &&
            marketIds.Contains(x.MarketId)).ToArrayAsync(ct);
        var fingerprints = marketIds.ToDictionary(id => id,
            id => FingerprintRules(rules.Where(x => x.MarketId == id)));
        var items = rows.Select(row =>
        {
            using var doc = JsonDocument.Parse(row.Snapshot);
            var snapshot = doc.RootElement;
            var stale = row.MarketId != currentMarketId || row.SprayFingerprint != facts.Fingerprint ||
                !snapshot.TryGetProperty("RuleFingerprint", out var saved) ||
                saved.GetString() != fingerprints[row.MarketId] ||
                HarvestEvidenceStale(snapshot, currentFarmerHarvest?.Date,
                    currentFarmerHarvest?.Revision);
            return ToResponse(row, stale);
        }).ToArray();
        return Results.Ok(new { items });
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
        var dateSource = request.HarvestDateSource?.Trim();
        if (evidence is { Length: > 1000 } || reason is null or { Length: 0 or > 2000 } ||
            dateSource is null or { Length: 0 or > 500 })
            return Validation("review", "Provide a finding and harvest-date source; evidence reference must be at most 1000 characters.");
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
        var farmerHarvest = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == actor.Value.CompanyId &&
                x.PlotSeasonId == request.PlotSeasonId && x.Kind == "HARVEST_REPORTED")
            .OrderByDescending(x => x.Revision).Select(x => new { x.Date, x.Revision }).FirstOrDefaultAsync(ct);
        var differsFromFarmer = farmerHarvest is not null && request.HarvestOn != farmerHarvest.Date;
        if (differsFromFarmer && (dateSource != "Purchasing-confirmed actual harvest" ||
            reason == "Automatic purchase screening from recorded source data"))
            return Problem(409, "HARVEST_DISCREPANCY_CONFIRMATION_REQUIRED",
                "A different actual harvest date requires a Purchasing confirmation note.");
        if (!differsFromFarmer && string.IsNullOrWhiteSpace(evidence))
            return Validation("evidenceRef", "Provide the source of this screening review.");
        var facts = await FactsAsync(db, actor.Value.CompanyId, request.PlotSeasonId, ct);
        var evaluation = await EvaluateAsync(db, actor.Value.CompanyId, request.MarketId,
            request.PlotSeasonId, request.HarvestOn, facts, ct);
        var status = evaluation.Status;
        var snapshot = JsonSerializer.Serialize(new { request.PlotSeasonId, request.MarketId,
            request.HarvestOn, FarmerReportedHarvestOn = farmerHarvest?.Date,
            FarmerReportedHarvestRevision = farmerHarvest?.Revision,
            HarvestDateDiffers = differsFromFarmer,
            HarvestDateSource = dateSource, EvaluationVersion = 2,
            evaluation.Findings, evaluation.RuleFingerprint, evaluation.NoSpraysConfirmed,
            evidenceRef = evidence, reason, facts.SprayCount, facts.PendingFarmerSubmissionCount,
            facts.IncompleteSprayItemCount,
            SprayAfterHarvest = facts.HasSprayAfter(request.HarvestOn), facts.Fingerprint });
        var row = new PreharvestReview { Id = Guid.NewGuid(), CompanyId = actor.Value.CompanyId,
            PlotSeasonId = request.PlotSeasonId, MarketId = request.MarketId, HarvestOn = request.HarvestOn,
            Status = status, EvidenceRef = evidence ?? "", Reason = reason, SprayFingerprint = facts.Fingerprint,
            Snapshot = snapshot, ReviewedBy = actor.Value.ActorId, ReviewedAt = clock.GetUtcNow() };
        db.PreharvestReviews.Add(row);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Created($"/api/preharvest/reviews?plotSeasonId={row.PlotSeasonId}", ToResponse(row));
    }

    private static async Task<IResult> QuickCheckAsync(PreharvestQuickCheckRequest request, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var actor = await ActorAsync(principal, access, db, ct);
        if (actor is null || actor.Value.Role is not (Roles.CustomerManager or Roles.PurchasingStaff)) return Results.Forbid();
        var plotSeason = await db.PlotSeasons.AsNoTracking()
            .Where(x => x.CompanyId == actor.Value.CompanyId && x.Id == request.PlotSeasonId)
            .Select(x => new { x.TargetMarketId }).SingleOrDefaultAsync(ct);
        if (plotSeason is null) return Problem(404, "PLOT_SEASON_NOT_FOUND", "Plot-season not found.");
        if (plotSeason.TargetMarketId is null)
            return Results.Ok(new { status = ReviewRequired, findings = new[] { "Set a target market on this plot-season before purchase screening." } });

        var milestones = await db.CropMilestones.AsNoTracking()
            .Where(x => x.CompanyId == actor.Value.CompanyId && x.PlotSeasonId == request.PlotSeasonId &&
                (x.Kind == "HARVEST_REPORTED" || x.Kind == "PLANNED_HARVEST"))
            .ToArrayAsync(ct);
        var harvest = milestones.Where(x => x.Kind == "HARVEST_REPORTED").OrderByDescending(x => x.Revision).FirstOrDefault()
            ?? milestones.Where(x => x.Kind == "PLANNED_HARVEST").OrderByDescending(x => x.Revision).FirstOrDefault();
        var harvestOn = request.HarvestOn ?? harvest?.Date;
        if (harvestOn is null)
            return Results.Ok(new { status = ReviewRequired, findings = new[] { "Record a planned or actual harvest date in the crop calendar before purchase screening." } });
        if (harvestOn == default(DateOnly))
            return Validation("harvestOn", "Enter a valid actual harvest date.");

        var reportedHarvest = milestones.Where(x => x.Kind == "HARVEST_REPORTED")
            .OrderByDescending(x => x.Revision).FirstOrDefault();
        var differs = request.HarvestOn.HasValue && reportedHarvest is not null &&
            reportedHarvest.Date != harvestOn.Value;
        if (differs && string.IsNullOrWhiteSpace(request.Reason))
            return Results.Ok(new { status = ReviewRequired, findings = new[] {
                "Actual harvest differs from the Farmer-reported date. Record one Purchasing confirmation note before screening this date." } });
        var source = request.HarvestOn.HasValue ? "Purchasing-confirmed actual harvest" :
            harvest!.Kind == "HARVEST_REPORTED" ? "Farmer-reported harvest in crop calendar" : "Farmer-planned harvest in crop calendar";
        return await CreateAsync(new PreharvestReviewRequest(request.PlotSeasonId, plotSeason.TargetMarketId.Value,
            harvestOn.Value, request.EvidenceRef ?? (differs ? "" : "System lookup: Farmer declarations, crop calendar and market use rules"),
            request.Reason ?? "Automatic purchase screening from recorded source data", source),
            principal, access, db, clock, ct);
    }

    internal sealed record Evaluation(string Status, string[] Findings, string RuleFingerprint, bool NoSpraysConfirmed);

    internal static async Task<Evaluation> EvaluateAsync(AppDbContext db, Guid companyId, Guid marketId,
        Guid plotSeasonId, DateOnly harvestOn, PreharvestFacts facts, CancellationToken ct)
    {
        var sprays = await CurrentSprayDeclarations.Query(db).AsNoTracking().Where(x => x.CompanyId == companyId &&
            x.PlotSeasonId == plotSeasonId).Select(x => new { x.Id, x.AppliedOn, x.TreatedAreaHa }).ToArrayAsync(ct);
        var sprayIds = sprays.Select(x => x.Id).ToArray();
        var items = await db.SprayItems.AsNoTracking().Where(x => x.CompanyId == companyId &&
            sprayIds.Contains(x.DeclarationId)).Select(x => new { x.Id, x.DeclarationId, x.ProductName,
                x.SubstanceId, x.AppliedAmount, x.AppliedUnit }).ToArrayAsync(ct);
        var itemIds = items.Select(x => x.Id).ToArray();
        var ingredients = await db.SprayItemIngredients.AsNoTracking().Where(x => x.CompanyId == companyId &&
            itemIds.Contains(x.SprayItemId)).Select(x => new { x.SprayItemId, x.SubstanceId }).ToArrayAsync(ct);
        var rules = await db.PreharvestUseRules.AsNoTracking().Where(x => x.CompanyId == companyId &&
            x.MarketId == marketId).OrderBy(x => x.Id).ToArrayAsync(ct);
        var ruleFingerprint = FingerprintRules(rules);
        var findings = new List<string>();
        var conflict = false;
        if (facts.PendingFarmerSubmissionCount > 0) findings.Add("An older Farmer declaration has not been recorded yet.");
        if (sprays.Any(x => !items.Any(item => item.DeclarationId == x.Id)))
            findings.Add("A spray declaration has no product items.");
        var acceptedNoSpray = false;
        if (sprays.Length == 0)
        {
            var submissions = await (from s in db.Set<FarmerSpraySubmission>().AsNoTracking()
                join a in db.Set<FarmerPlotSeasonAssignment>().AsNoTracking() on s.AssignmentId equals a.Id
                where s.CompanyId == companyId && a.CompanyId == companyId &&
                    a.PlotSeasonId == plotSeasonId && (s.Status == "RECORDED" || s.Status == "ACCEPTED") && s.OfficialDeclarationId == null
                select s.Payload).ToArrayAsync(ct);
            acceptedNoSpray = submissions.Any(payload =>
            {
                using var doc = JsonDocument.Parse(payload);
                return doc.RootElement.TryGetProperty("noSpraysConfirmed", out var value) && value.GetBoolean();
            });
            if (!acceptedNoSpray) findings.Add("No Farmer declaration of no spraying has been recorded.");
        }
        var evaluatedItems = items.SelectMany(item =>
        {
            var ids = ingredients.Where(i => i.SprayItemId == item.Id).Select(i => (Guid?)i.SubstanceId).ToArray();
            return (ids.Length > 0 ? ids : [item.SubstanceId]).Select(id => new {
                item.DeclarationId, item.ProductName, SubstanceId = id, item.AppliedAmount, item.AppliedUnit });
        });
        foreach (var item in evaluatedItems)
        {
            var spray = sprays.Single(x => x.Id == item.DeclarationId);
            if (spray.AppliedOn > harvestOn) { conflict = true; findings.Add("Spray date follows planned harvest."); continue; }
            if (item.SubstanceId is null || string.IsNullOrWhiteSpace(item.ProductName))
            { findings.Add("Spray product or substance is missing."); continue; }
            var matches = rules.Where(x => x.SubstanceId == item.SubstanceId &&
                string.Equals(x.ProductName, item.ProductName.Trim(), StringComparison.OrdinalIgnoreCase) &&
                x.EffectiveFrom <= spray.AppliedOn && x.EffectiveTo >= spray.AppliedOn)
                .OrderByDescending(x => x.ReviewedAt).ToArray();
            if (matches.Length == 0 || matches.Length > 1 && matches[0].ReviewedAt == matches[1].ReviewedAt)
            { findings.Add("An unambiguous effective reviewed product and market rule is required."); continue; }
            var rule = matches[0];
            if (rule.Decision == "PROHIBITED") { conflict = true; findings.Add("Reviewed market rule prohibits this product."); continue; }
            if (spray.TreatedAreaHa is not > 0 || item.AppliedAmount is not > 0 ||
                string.IsNullOrWhiteSpace(item.AppliedUnit))
            { findings.Add("Spray amount, unit or treated area is missing."); continue; }
            var amount = item.AppliedAmount.Value;
            var appliedUnit = item.AppliedUnit!.ToUpperInvariant();
            var comparable = (appliedUnit, rule.ProductUnit) switch
            {
                ("ML", "L") or ("G", "KG") => amount / 1000m,
                ("L", "ML") or ("KG", "G") => amount * 1000m,
                _ when appliedUnit == rule.ProductUnit => amount,
                _ => -1m
            };
            if (comparable < 0) { findings.Add("Product amount unit cannot be compared with the reviewed rule."); continue; }
            if (comparable / spray.TreatedAreaHa.Value > rule.MaxAmountPerHa)
            { conflict = true; findings.Add("Applied product rate exceeds the reviewed label limit."); }
            if (harvestOn.DayNumber - spray.AppliedOn.DayNumber < rule.MinimumDaysBeforeHarvest)
            { conflict = true; findings.Add("Planned harvest is before the reviewed minimum interval."); }
        }
        if (facts.IncompleteSprayItemCount > 0 && !findings.Any(x => x.Contains("missing")))
            findings.Add("Spray history has incomplete items.");
        var status = conflict ? Ineligible : findings.Count == 0 && facts.PendingFarmerSubmissionCount == 0 &&
            (sprays.Length > 0 || acceptedNoSpray) ? Eligible : ReviewRequired;
        if (status == Eligible) findings.Add("Use and market rule screening passed; sample laboratory assessment is still required.");
        return new Evaluation(status, findings.ToArray(), ruleFingerprint, acceptedNoSpray);
    }

    private static string FingerprintRules(IEnumerable<PreharvestUseRule> rules)
    {
        var canonical = JsonSerializer.Serialize(rules.OrderBy(x => x.Id).Select(x => new { x.Id, x.ProductName, x.SubstanceId,
            x.ProductUnit, x.MaxAmountPerHa, x.MinimumDaysBeforeHarvest, x.Decision,
            x.SourceReference, x.EffectiveFrom, x.EffectiveTo }));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static async Task<PreharvestFacts> FactsAsync(AppDbContext db, Guid companyId,
        Guid plotSeasonId, CancellationToken ct)
    {
        var sprays = await CurrentSprayDeclarations.Query(db).AsNoTracking().Where(x => x.CompanyId == companyId &&
                x.PlotSeasonId == plotSeasonId).OrderBy(x => x.AppliedOn).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.AppliedOn, x.RecordedAt, x.TreatedAreaHa }).ToArrayAsync(ct);
        var sprayIds = sprays.Select(x => x.Id).ToArray();
        var items = await db.SprayItems.AsNoTracking().Where(x => x.CompanyId == companyId &&
                sprayIds.Contains(x.DeclarationId)).OrderBy(x => x.DeclarationId).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.DeclarationId, x.ProductName, x.SubstanceId, x.AppliedAmount,
                x.AppliedUnit, x.LabelConcentration, x.LabelConcentrationUnit }).ToArrayAsync(ct);
        var itemIds = items.Select(x => x.Id).ToArray();
        var ingredients = await db.SprayItemIngredients.AsNoTracking().Where(x => x.CompanyId == companyId &&
                itemIds.Contains(x.SprayItemId)).OrderBy(x => x.SprayItemId).ThenBy(x => x.SubstanceId)
            .Select(x => new { x.SprayItemId, x.SubstanceId, x.LabelConcentration, x.LabelConcentrationUnit }).ToArrayAsync(ct);
        var submissions = await (from submission in db.Set<FarmerSpraySubmission>().AsNoTracking()
            join assignment in db.Set<FarmerPlotSeasonAssignment>().AsNoTracking()
                on submission.AssignmentId equals assignment.Id
            where submission.CompanyId == companyId && assignment.CompanyId == companyId &&
                assignment.PlotSeasonId == plotSeasonId
            orderby submission.Id
            select new { submission.Id, submission.Status, submission.RevisionNo,
                submission.UpdatedAt }).ToArrayAsync(ct);
        var farmerHarvest = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == companyId &&
                x.PlotSeasonId == plotSeasonId && x.Kind == "HARVEST_REPORTED")
            .OrderByDescending(x => x.Revision).Select(x => new { x.Date, x.Revision }).FirstOrDefaultAsync(ct);
        // Keep existing review fingerprints stable when no mixed-product ingredients are present.
        var canonical = farmerHarvest is null
            ? ingredients.Length == 0 ? JsonSerializer.Serialize(new { sprays, items, submissions })
                : JsonSerializer.Serialize(new { sprays, items, ingredients, submissions })
            : ingredients.Length == 0 ? JsonSerializer.Serialize(new { sprays, items, submissions, farmerHarvest })
                : JsonSerializer.Serialize(new { sprays, items, ingredients, submissions, farmerHarvest });
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var pending = submissions.Count(x => x.Status is "DRAFT" or "SUBMITTED" or "NEEDS_INFORMATION");
        var incomplete = items.Count(x => x.SubstanceId is null && !ingredients.Any(i => i.SprayItemId == x.Id) || x.AppliedAmount is null ||
            x.AppliedUnit is null || sprays.First(s => s.Id == x.DeclarationId).TreatedAreaHa is null);
        return new PreharvestFacts(fingerprint, sprays.Length, pending, incomplete,
            sprays.Select(x => x.AppliedOn).ToArray());
    }

    internal sealed record PreharvestFacts(string Fingerprint, int SprayCount,
        int PendingFarmerSubmissionCount, int IncompleteSprayItemCount, IReadOnlyList<DateOnly> SprayDates)
    {
        public bool HasSprayAfter(DateOnly harvestOn) => SprayDates.Any(x => x > harvestOn);
    }

    private static PreharvestReviewResponse ToResponse(PreharvestReview row, bool stale = false)
    {
        using var doc = JsonDocument.Parse(row.Snapshot);
        var facts = doc.RootElement;
        var sprayCount = facts.GetProperty("SprayCount").GetInt32();
        var currentVersion = facts.TryGetProperty("EvaluationVersion", out var version) && version.GetInt32() == 2;
        var status = row.Status == Eligible && (!currentVersion || stale) ? ReviewRequired : row.Status;
        return new PreharvestReviewResponse(row.Id, row.PlotSeasonId, row.MarketId, row.HarvestOn,
            status, row.Status, sprayCount,
            facts.GetProperty("PendingFarmerSubmissionCount").GetInt32(), row.EvidenceRef, row.Reason,
            row.ReviewedAt, row.ReviewedBy,
            facts.TryGetProperty("IncompleteSprayItemCount", out var incomplete) ? incomplete.GetInt32() : 0,
            facts.TryGetProperty("NoSpraysConfirmed", out var noSprays) && noSprays.GetBoolean(),
            stale ? ["Spray history, Farmer harvest declaration, target market or reviewed market rules changed; record a new screening review."] :
            facts.TryGetProperty("Findings", out var findings) ? findings.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() :
                ["Historical review lacks verified screening inputs."],
            facts.TryGetProperty("HarvestDateSource", out var source) ? source.GetString() : null);
    }

    internal static bool HarvestEvidenceStale(JsonElement snapshot, DateOnly? currentFarmerHarvest,
        int? currentFarmerRevision)
    {
        if (snapshot.TryGetProperty("FarmerReportedHarvestOn", out var reported))
        {
            var recorded = reported.ValueKind == JsonValueKind.Null ? (DateOnly?)null :
                DateOnly.ParseExact(reported.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var revision = snapshot.TryGetProperty("FarmerReportedHarvestRevision", out var savedRevision) &&
                savedRevision.ValueKind != JsonValueKind.Null ? savedRevision.GetInt32() : (int?)null;
            return recorded != currentFarmerHarvest || revision != currentFarmerRevision;
        }
        // Without the historical Farmer date and revision, a later declaration cannot be verified.
        return currentFarmerHarvest.HasValue;
    }

    private static IResult Problem(int status, string code, string title) => Results.Problem(statusCode: status,
        title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
    private static IResult Validation(string key, string message) => Results.ValidationProblem(
        new Dictionary<string, string[]> { [key] = [message] });
}
