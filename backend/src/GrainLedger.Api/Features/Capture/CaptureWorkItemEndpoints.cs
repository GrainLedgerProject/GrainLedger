using GrainLedger.Api.Features.Identity;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace GrainLedger.Api.Features.Capture;

public sealed record CaptureWorkItem(string Kind, Guid FarmerId, string FarmerCode,
    Guid? PlotSeasonId, string? PlotCode, Guid? ProcurementId, string? ProcurementCode,
    DateOnly? DueOn, string Detail);

public static class CaptureWorkItemEndpoints
{
    public static IEndpointRouteBuilder MapCaptureWorkItemEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/capture/work-items", ListAsync).RequireAuthorization("procurement-costs.read")
            .AddEndpointFilter<NoStoreFilter>().WithTags("Capture work items");
        return endpoints;
    }

    private static async Task<IResult> ListAsync(Guid? seasonId, DateOnly? from, DateOnly? to,
        int? page, int? pageSize, ICurrentAccess access, AppDbContext db,
        TimeProvider clock, CancellationToken ct)
    {
        var actor = await access.GetActiveActorAsync(ct);
        if (actor?.Role is not (Roles.PurchasingStaff or Roles.CustomerManager) ||
            actor.OrganizationId is not { } companyId ||
            !await CropSeasonEndpoints.HasPermissionInTransactionAsync(db, actor.Id,
                "procurement-costs.read", companyId, ct: ct) ||
            !(await CropSeasonEndpoints.HasPermissionInTransactionAsync(db, actor.Id,
                "farms.read", companyId, ct: ct) ||
              await CropSeasonEndpoints.HasPermissionInTransactionAsync(db, actor.Id,
                "farms.write", companyId, ct: ct))) return Results.Forbid();
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).DateTime);
        var start = from ?? today.AddDays(-7);
        var end = to ?? today.AddDays(30);
        var currentPage = page ?? 1;
        var size = pageSize ?? 30;
        if (seasonId is null || seasonId == Guid.Empty || start > end || end.DayNumber - start.DayNumber > 366 ||
            currentPage < 1 || size is < 1 or > 100 || (long)(currentPage - 1) * size > int.MaxValue)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["query"] =
                ["Select a crop season and use a valid date range (up to one year) and pagination."] });
        var seasonExists = await db.CropSeasons.AsNoTracking().AnyAsync(x => x.Id == seasonId &&
            x.CompanyId == companyId && !x.IsDeleted, ct);
        if (!seasonExists) return Results.NotFound();
        var plots = await (from ps in db.PlotSeasons.AsNoTracking()
            join plot in db.Plots.AsNoTracking() on new { ps.CompanyId, Id = ps.PlotId }
                equals new { plot.CompanyId, plot.Id }
            join farmer in db.Farmers.AsNoTracking() on new { plot.CompanyId, Id = plot.FarmerId }
                equals new { farmer.CompanyId, farmer.Id }
            where ps.CompanyId == companyId && ps.SeasonId == seasonId && !ps.IsDeleted
            select new { ps.Id, ps.TargetMarketId, PlotCode = plot.Code, FarmerId = farmer.Id,
                FarmerCode = farmer.Code }).ToArrayAsync(ct);
        var plotIds = plots.Select(x => x.Id).ToArray();
        var milestones = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == companyId &&
            plotIds.Contains(x.PlotSeasonId) &&
            (x.Kind == "PLANNED_HARVEST" || x.Kind == "HARVEST_REPORTED"))
            .OrderByDescending(x => x.Revision).ThenByDescending(x => x.RecordedAt).ToArrayAsync(ct);
        var latestDates = milestones.GroupBy(x => (x.PlotSeasonId, x.Kind))
            .ToDictionary(x => x.Key, x => x.First());
        var reviews = await db.PreharvestReviews.AsNoTracking().Where(x => x.CompanyId == companyId &&
            plotIds.Contains(x.PlotSeasonId)).OrderByDescending(x => x.ReviewedAt).ThenByDescending(x => x.Id)
            .ToArrayAsync(ct);
        var purchasedPlotIds = await (from line in db.ProcurementItems.AsNoTracking()
            join receipt in db.Procurements.AsNoTracking() on new { line.CompanyId, Id = line.ProcurementId }
                equals new { receipt.CompanyId, Id = receipt.Id }
            where line.CompanyId == companyId && plotIds.Contains(line.PlotSeasonId) && receipt.Status == "COMMITTED"
            select line.PlotSeasonId).Distinct().ToArrayAsync(ct);
        var items = new List<CaptureWorkItem>();
        foreach (var plot in plots.Where(x => !purchasedPlotIds.Contains(x.Id)))
        {
            var harvest = latestDates.GetValueOrDefault((plot.Id, "HARVEST_REPORTED")) ??
                latestDates.GetValueOrDefault((plot.Id, "PLANNED_HARVEST"));
            DateOnly? due = harvest is null ? null : (harvest.Date < today ? today : harvest.Date);
            if (!due.HasValue || due < start || due > end) continue;
            if (plot.TargetMarketId is { } marketId)
            {
                var review = reviews.FirstOrDefault(x => x.PlotSeasonId == plot.Id);
                if (review is null)
                {
                    var facts = await PreharvestEndpoints.FactsAsync(db, companyId, plot.Id, ct);
                    var evaluation = await PreharvestEndpoints.EvaluateAsync(db, companyId, marketId,
                        plot.Id, due.Value, facts, ct);
                    if (facts.SprayCount > 0 || evaluation.NoSpraysConfirmed)
                        items.Add(new("SCREENING_NOT_RECORDED", plot.FarmerId, plot.FarmerCode,
                            plot.Id, plot.PlotCode, null, null, due, "Farmer spraying history and harvest date are available; run the eligibility check."));
                }
                else
                {
                    using var snapshot = JsonDocument.Parse(review.Snapshot);
                    var facts = await PreharvestEndpoints.FactsAsync(db, companyId, plot.Id, ct);
                    var evaluation = await PreharvestEndpoints.EvaluateAsync(db, companyId, review.MarketId,
                        plot.Id, review.HarvestOn, facts, ct);
                    var farmerHarvest = latestDates.GetValueOrDefault((plot.Id, "HARVEST_REPORTED"));
                    var stale = review.MarketId != plot.TargetMarketId || review.HarvestOn != harvest!.Date ||
                        review.SprayFingerprint != facts.Fingerprint ||
                        !snapshot.RootElement.TryGetProperty("RuleFingerprint", out var saved) ||
                        saved.GetString() != evaluation.RuleFingerprint ||
                        PreharvestEndpoints.HarvestEvidenceStale(snapshot.RootElement,
                            farmerHarvest?.Date, farmerHarvest?.Revision);
                    if (stale)
                        items.Add(new("SCREENING_RECHECK", plot.FarmerId, plot.FarmerCode,
                            plot.Id, plot.PlotCode, null, null, due,
                            "Field inputs or rules changed after screening; run the eligibility check again."));
                }
            }
        }

        var receipts = await (from receipt in db.Procurements.AsNoTracking()
            join line in db.ProcurementItems.AsNoTracking() on new { receipt.CompanyId, Id = receipt.Id }
                equals new { line.CompanyId, Id = line.ProcurementId }
            where receipt.CompanyId == companyId && plotIds.Contains(line.PlotSeasonId) &&
                (actor.Role == Roles.CustomerManager || receipt.ReceivedBy == actor.Id)
            select new { ReceiptId = receipt.Id, receipt.Code, receipt.FarmerId, receipt.ReceivedAt,
                ItemId = line.Id, line.PlotSeasonId }).ToArrayAsync(ct);
        var scheduleRows = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == companyId &&
            plotIds.Contains(x.PlotSeasonId) && (x.Kind == "PLANNED_PROCUREMENT" ||
                x.Kind == "PROCUREMENT_PROPOSED" || x.Kind == "PROCUREMENT_COUNTERED" ||
                x.Kind == "PROCUREMENT_CONFIRMED" || x.Kind == "PROCUREMENT_CANCELLED"))
            .OrderByDescending(x => x.Revision).ThenByDescending(x => x.RecordedAt).ToArrayAsync(ct);
        foreach (var plot in plots.Where(x => !receipts.Any(r => r.PlotSeasonId == x.Id)))
        {
            var harvest = latestDates.GetValueOrDefault((plot.Id, "HARVEST_REPORTED")) ??
                latestDates.GetValueOrDefault((plot.Id, "PLANNED_HARVEST"));
            var schedule = scheduleRows.FirstOrDefault(x => x.PlotSeasonId == plot.Id &&
                CropScheduleEndpoints.IsScheduleKind(x.Kind));
            var legacy = schedule is null ? scheduleRows.FirstOrDefault(x => x.PlotSeasonId == plot.Id &&
                x.Kind == "PLANNED_PROCUREMENT") : null;
            var kind = schedule?.Kind;
            string? task = null;
            string? detail = null;
            DateOnly? due = null;
            if (kind == "PROCUREMENT_COUNTERED")
            {
                task = "APPOINTMENT_COUNTERED"; due = today;
                detail = "Farmer proposed another collection date; confirm it or propose a new date.";
            }
            else if (kind == "PROCUREMENT_CONFIRMED" && harvest is not null &&
                schedule!.Date < harvest.Date)
            {
                task = "APPOINTMENT_CONFLICT"; due = today;
                detail = "The confirmed collection date now precedes the latest harvest date; reschedule with Farmer.";
            }
            else if (kind == "PROCUREMENT_CONFIRMED" && schedule!.Date <= today)
            {
                task = "APPOINTMENT_DUE"; due = today;
                detail = "Collection appointment is due; confirm the actual harvest and weighing, then record a PRC or reschedule.";
            }
            else if (schedule is null && legacy is not null)
            {
                task = "APPOINTMENT_UNCONFIRMED"; due = today;
                detail = "This older calendar appointment was not confirmed by Farmer. Contact Farmer and propose a confirmed collection date.";
            }
            else if (schedule is null || kind == "PROCUREMENT_CANCELLED")
            {
                var actual = latestDates.GetValueOrDefault((plot.Id, "HARVEST_REPORTED"));
                if (actual is not null)
                {
                    task = "HARVEST_REPORTED_NO_APPOINTMENT"; due = today;
                    detail = "Harvest has been recorded but no collection date is confirmed. Contact Farmer and arrange collection.";
                }
                else if (harvest is not null && harvest.Date >= today && harvest.Date <= today.AddDays(7))
                {
                    task = "HARVEST_NEAR_NO_APPOINTMENT"; due = harvest.Date;
                    detail = "Planned harvest is within seven days. Contact Farmer to confirm progress and propose a collection date.";
                }
            }
            if (task is not null && due.HasValue && due.Value >= start && due.Value <= end)
                items.Add(new(task, plot.FarmerId, plot.FarmerCode, plot.Id, plot.PlotCode,
                    null, null, due, detail!));
        }
        var receiptGroups = receipts.GroupBy(x => x.ReceiptId).ToArray();
        var receiptIds = receiptGroups.Select(x => x.Key).ToArray();
        var pricedLines = await db.Set<ProcurementCostRecord>().AsNoTracking().Where(x =>
            x.CompanyId == companyId && receiptIds.Contains(x.ProcurementId) &&
            x.Category == "PURCHASE" && x.Status == "ACTIVE" && x.ProcurementItemId.HasValue)
            .Select(x => x.ProcurementItemId!.Value).ToArrayAsync(ct);
        var priced = pricedLines.ToHashSet();
        foreach (var group in receiptGroups)
        {
            var receipt = group.First();
            var day = DateOnly.FromDateTime(receipt.ReceivedAt.ToOffset(TimeSpan.FromHours(7)).DateTime);
            if (day < start || day > end) continue;
            var plot = plots.First(x => x.Id == receipt.PlotSeasonId);
            var missingPrice = group.Count(x => !priced.Contains(x.ItemId));
            if (missingPrice > 0)
                items.Add(new("PURCHASE_PRICE_MISSING", plot.FarmerId, plot.FarmerCode,
                    null, null, receipt.ReceiptId, receipt.Code, day,
                    $"{missingPrice} PRC line(s) have no current purchase price."));
        }
        var ordered = items.OrderBy(x => x.DueOn).ThenBy(x => x.Kind).ThenBy(x => x.FarmerCode)
            .ThenBy(x => x.PlotCode).ThenBy(x => x.ProcurementCode).ToArray();
        return Results.Ok(new { items = ordered.Skip((currentPage - 1) * size).Take(size).ToArray(),
            page = currentPage, pageSize = size, totalCount = ordered.Length,
            hasMore = (long)currentPage * size < ordered.Length, from = start, to = end });
    }
}
