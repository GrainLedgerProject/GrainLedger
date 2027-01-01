using System.Security.Claims;
using System.Globalization;
using GrainLedger.Api.Features.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

public sealed record CropMilestoneInput(string Kind, DateOnly Date, int ExpectedRevision, string? EvidenceRef);
public sealed record CropMilestoneView(string Kind, DateOnly Date, int Revision, string? EvidenceRef,
    Guid RecordedBy, DateTimeOffset RecordedAt);
public sealed record CropCalendarEvent(string Kind, DateOnly Date, string Label, string Source,
    string? Reference = null, decimal? TreatedAreaHa = null,
    IReadOnlyList<CropCalendarSprayProduct>? SprayProducts = null, Guid? SourceId = null);
public sealed record CropCalendarSprayProduct(string Name, decimal? AppliedAmount, string? AppliedUnit,
    string[] ActiveSubstances, int? PhiDays, bool PhiSimulated, DateOnly? EarliestHarvestOn,
    string PhiNote);
public sealed record SeasonCalendarEvent(Guid PlotSeasonId, string Kind, DateOnly Date, Guid SourceId,
    string? ProductName = null);

public static class CropCalendarEndpoints
{
    public static IEndpointRouteBuilder MapCropCalendarEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapCaptureNotificationEndpoints();
        endpoints.MapGet("/api/crop-calendar/overview", OverviewAsync).RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().WithTags("Crop calendar");
        endpoints.MapGet("/api/crop-calendar/farmer/seasons", FarmerSeasonsAsync)
            .RequireAuthorization("farmer.self.read").AddEndpointFilter<NoStoreFilter>().WithTags("Crop calendar");
        endpoints.MapGet("/api/crop-calendar/farmer/schedule-actions", CropScheduleEndpoints.FarmerActionsAsync)
            .RequireAuthorization("farmer.self.read").AddEndpointFilter<NoStoreFilter>().WithTags("Crop calendar");
        endpoints.MapGet("/api/crop-calendar/harvest-updates", CropScheduleEndpoints.HarvestUpdatesAsync)
            .RequireAuthorization().AddEndpointFilter<NoStoreFilter>().WithTags("Crop calendar");
        endpoints.MapGet("/api/crop-calendar/seasons/{seasonId:guid}/month", SeasonMonthAsync)
            .RequireAuthorization().AddEndpointFilter<NoStoreFilter>().WithTags("Crop calendar");
        var group = endpoints.MapGroup("/api/crop-calendar/plot-seasons").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Crop calendar");
        group.MapGet("/{id:guid}", GetAsync);
        group.MapPost("/{id:guid}/milestones", RecordAsync);
        group.MapGet("/{id:guid}/procurement-schedule", CropScheduleEndpoints.GetAsync);
        group.MapPost("/{id:guid}/procurement-schedule", CropScheduleEndpoints.RecordAsync);
        return endpoints;
    }

    private static async Task<IResult> FarmerSeasonsAsync(ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var actor = await access.GetActiveActorAsync(ct);
        if (actor?.Role != Roles.Farmer || actor.OrganizationId is not null) return Results.Forbid();
        var seasons = await (from link in db.Set<FarmerAccessLink>().AsNoTracking()
            join assignment in db.Set<FarmerPlotSeasonAssignment>().AsNoTracking() on link.Id equals assignment.AccessLinkId
            join ps in db.PlotSeasons.AsNoTracking() on new { assignment.CompanyId, Id = assignment.PlotSeasonId }
                equals new { ps.CompanyId, ps.Id }
            join plot in db.Plots.AsNoTracking() on new { ps.CompanyId, Id = ps.PlotId }
                equals new { plot.CompanyId, plot.Id }
            join season in db.CropSeasons.AsNoTracking() on new { ps.CompanyId, Id = ps.SeasonId }
                equals new { season.CompanyId, season.Id }
            join company in db.Organizations.AsNoTracking() on ps.CompanyId equals company.Id
            where link.UserId == actor.Id && link.CompanyId == ps.CompanyId &&
                link.FarmerId == plot.FarmerId && link.Status == "ACTIVE" && assignment.Status == "ACTIVE"
            select new { season.Id, season.Name, season.StartsOn, season.EndsOn, CompanyName = company.Name })
            .Distinct().OrderByDescending(x => x.StartsOn).ThenBy(x => x.Id).ToArrayAsync(ct);
        return Results.Ok(new { items = seasons });
    }

    private static async Task<IResult> SeasonMonthAsync(Guid seasonId, DateOnly monthStart, bool? wholeSeason,
        ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        if (monthStart == default || monthStart.Day != 1 || monthStart.Year == 9999 && monthStart.Month == 12)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["monthStart"] = ["Use the first day of a valid month."] });
        var actor = await access.GetActiveActorAsync(ct);
        if (actor?.Role is not (Roles.PurchasingStaff or Roles.CustomerManager or Roles.Farmer)) return Results.Forbid();
        var farmer = actor.Role == Roles.Farmer;
        if (farmer && actor.OrganizationId is not null) return Results.Forbid();
        if (!farmer && (actor.OrganizationId is not { } companyId ||
            !await access.CanAccessOrganizationAsync(companyId, ct))) return Results.Forbid();
        if (farmer && !await access.HasPermissionAsync("farmer.self.read", ct)) return Results.Forbid();

        var season = await db.CropSeasons.AsNoTracking().Where(x => x.Id == seasonId &&
            (farmer || x.CompanyId == actor.OrganizationId))
            .Select(x => new { x.Id, x.CompanyId, x.Name, x.StartsOn, x.EndsOn }).SingleOrDefaultAsync(ct);
        if (season is null) return Results.NotFound();
        var plotQuery = from ps in db.PlotSeasons.AsNoTracking()
            join plot in db.Plots.AsNoTracking() on new { ps.CompanyId, Id = ps.PlotId } equals new { plot.CompanyId, plot.Id }
            join owner in db.Farmers.AsNoTracking() on new { plot.CompanyId, Id = plot.FarmerId } equals new { owner.CompanyId, owner.Id }
            where ps.CompanyId == season.CompanyId && ps.SeasonId == seasonId
            select new { PlotSeasonId = ps.Id, PlotCode = plot.Code, FarmerCode = owner.Code,
                FarmerName = owner.Name, FarmerId = owner.Id, ps.TargetMarketId };
        if (farmer)
        {
            var permitted = from link in db.Set<FarmerAccessLink>().AsNoTracking()
                join assignment in db.Set<FarmerPlotSeasonAssignment>().AsNoTracking() on link.Id equals assignment.AccessLinkId
                where link.UserId == actor.Id && link.CompanyId == season.CompanyId &&
                    link.Status == "ACTIVE" && assignment.CompanyId == season.CompanyId && assignment.Status == "ACTIVE"
                select new { assignment.PlotSeasonId, link.FarmerId };
            plotQuery = from plot in plotQuery
                where permitted.Any(x => x.PlotSeasonId == plot.PlotSeasonId && x.FarmerId == plot.FarmerId)
                select plot;
        }
        var plots = await plotQuery.OrderBy(x => x.FarmerCode).ThenBy(x => x.PlotCode)
            .ThenBy(x => x.PlotSeasonId).ToArrayAsync(ct);
        if (farmer && plots.Length == 0) return Results.NotFound();
        var ids = plots.Select(x => x.PlotSeasonId).ToArray();
        var events = new List<SeasonCalendarEvent>();
        var milestones = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == season.CompanyId && ids.Contains(x.PlotSeasonId))
            .OrderByDescending(x => x.Revision).ThenByDescending(x => x.RecordedAt).ThenByDescending(x => x.Id).ToArrayAsync(ct);
        var schedules = milestones.Where(x => CropScheduleEndpoints.IsScheduleKind(x.Kind))
            .GroupBy(x => x.PlotSeasonId).ToDictionary(x => x.Key, x => x.First());
        foreach (var row in milestones.Where(x => !CropScheduleEndpoints.IsScheduleKind(x.Kind) &&
            (x.Kind != "PLANNED_PROCUREMENT" || !schedules.ContainsKey(x.PlotSeasonId)))
            .GroupBy(x => (x.PlotSeasonId, x.Kind)).Select(x => x.First()))
            events.Add(new SeasonCalendarEvent(row.PlotSeasonId, row.Kind, row.Date, row.Id));
        foreach (var row in schedules.Values.Where(x => x.Kind != "PROCUREMENT_CANCELLED"))
            events.Add(new SeasonCalendarEvent(row.PlotSeasonId,
                row.Kind == "PROCUREMENT_CONFIRMED" ? "PLANNED_PROCUREMENT" : "PROCUREMENT_PROPOSAL",
                row.Date, row.Id));

        var sprays = await CurrentSprayDeclarations.Query(db).AsNoTracking()
            .Where(x => x.CompanyId == season.CompanyId && ids.Contains(x.PlotSeasonId))
            .Select(x => new { x.Id, x.PlotSeasonId, x.AppliedOn }).ToArrayAsync(ct);
        var sprayIds = sprays.Select(x => x.Id).ToArray();
        var sprayItems = await db.SprayItems.AsNoTracking()
            .Where(x => x.CompanyId == season.CompanyId && sprayIds.Contains(x.DeclarationId))
            .Select(x => new { x.Id, x.DeclarationId, x.ProductName }).ToArrayAsync(ct);
        var marketIds = plots.Where(x => x.TargetMarketId.HasValue).Select(x => x.TargetMarketId!.Value).Distinct().ToArray();
        var products = await db.PesticideProducts.AsNoTracking().Where(x => x.CompanyId == season.CompanyId && marketIds.Contains(x.MarketId))
            .Select(x => new { x.Id, x.MarketId, x.Name }).ToArrayAsync(ct);
        var productIds = products.Select(x => x.Id).ToArray();
        var uses = await db.PesticideProductUses.AsNoTracking().Where(x => x.CompanyId == season.CompanyId && productIds.Contains(x.ProductId))
            .Select(x => new { x.ProductId, x.PhiDays }).ToArrayAsync(ct);
        var markets = plots.ToDictionary(x => x.PlotSeasonId, x => x.TargetMarketId);
        foreach (var spray in sprays)
        {
            events.Add(new SeasonCalendarEvent(spray.PlotSeasonId, "SPRAY", spray.AppliedOn, spray.Id));
            foreach (var item in sprayItems.Where(x => x.DeclarationId == spray.Id && !string.IsNullOrWhiteSpace(x.ProductName)))
            {
                var matches = products.Where(x => x.MarketId == markets[spray.PlotSeasonId] &&
                    string.Equals(x.Name, item.ProductName!.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length != 1) continue;
                var productUses = uses.Where(x => x.ProductId == matches[0].Id).ToArray();
                if (productUses.Length == 0 || productUses.Any(x => !x.PhiDays.HasValue)) continue;
                events.Add(new SeasonCalendarEvent(spray.PlotSeasonId, "PHI_END",
                    spray.AppliedOn.AddDays(productUses.Max(x => x.PhiDays)!.Value), item.Id, item.ProductName!.Trim()));
            }
        }
        var receipts = await (from item in db.ProcurementItems.AsNoTracking()
            join receipt in db.Procurements.AsNoTracking() on item.ProcurementId equals receipt.Id
            where item.CompanyId == season.CompanyId && receipt.CompanyId == season.CompanyId &&
                ids.Contains(item.PlotSeasonId) && receipt.Status == "COMMITTED"
            select new { item.PlotSeasonId, item.HarvestedOn, receipt.Id, receipt.ReceivedAt }).ToArrayAsync(ct);
        foreach (var receipt in receipts)
        {
            if (receipt.HarvestedOn is { } harvested)
                events.Add(new SeasonCalendarEvent(receipt.PlotSeasonId, "HARVEST_ON_PRC", harvested, receipt.Id));
            events.Add(new SeasonCalendarEvent(receipt.PlotSeasonId, "PROCUREMENT",
                DateOnly.FromDateTime(receipt.ReceivedAt.ToOffset(TimeSpan.FromHours(7)).DateTime), receipt.Id));
        }
        var monthEnd = monthStart.AddMonths(1);
        var visible = events.Distinct().Where(x => wholeSeason == true || x.Date >= monthStart && x.Date < monthEnd)
            .OrderBy(x => x.Date).ThenBy(x => x.Kind).ThenBy(x => x.PlotSeasonId).ThenBy(x => x.SourceId).ToArray();
        return Results.Ok(new { seasonId = season.Id, seasonName = season.Name, monthStart, season.StartsOn, season.EndsOn,
            canRecordFarmerDates = farmer, canRecordCropDates = farmer || actor.Role == Roles.PurchasingStaff,
            canPlanProcurement = actor.Role == Roles.PurchasingStaff,
            plots = plots.Select(x => new { x.PlotSeasonId, x.PlotCode, x.FarmerCode, x.FarmerName }).ToArray(), events = visible });
    }

    private static async Task<IResult> OverviewAsync(DateOnly? from, DateOnly? to, string? q, bool? bySeason, Guid? seasonId,
        bool? excludePurchased,
        int? page, int? pageSize, ClaimsPrincipal principal, ICurrentAccess access, AppDbContext db,
        TimeProvider clock, CancellationToken ct)
    {
        var user = await access.GetActiveActorAsync(ct);
        if (user?.Role is not (Roles.PurchasingStaff or Roles.CustomerManager) ||
            user.OrganizationId is not { } companyId)
            return Results.Forbid();
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).DateTime);
        var start = from ?? new DateOnly(today.Year, today.Month, 1);
        var end = to ?? start.AddMonths(1).AddDays(-1);
        var allSeasons = bySeason == true && from is null && to is null;
        var currentPage = page ?? 1; var size = pageSize ?? 30;
        if (start > end || end.DayNumber - start.DayNumber > 366 || currentPage < 1 || size is < 1 or > 100 || q?.Length > 100)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["range"] = ["Use a valid range up to one year, page and search text."] });
        var query = from ps in db.PlotSeasons.AsNoTracking()
            join plot in db.Plots.AsNoTracking() on new { ps.CompanyId, Id = ps.PlotId } equals new { plot.CompanyId, plot.Id }
            join farmer in db.Farmers.AsNoTracking() on new { plot.CompanyId, Id = plot.FarmerId } equals new { farmer.CompanyId, farmer.Id }
            join season in db.CropSeasons.AsNoTracking() on new { ps.CompanyId, Id = ps.SeasonId } equals new { season.CompanyId, season.Id }
            where ps.CompanyId == companyId && !ps.IsDeleted && !season.IsDeleted &&
                (seasonId == null || season.Id == seasonId) &&
                (allSeasons || season.StartsOn <= end && season.EndsOn >= start)
            select new { ps.Id, PlotCode = plot.Code, FarmerCode = farmer.Code, FarmerName = farmer.Name,
                SeasonId = season.Id, SeasonName = season.Name, season.StartsOn, season.EndsOn };
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(x => EF.Functions.ILike(x.PlotCode, pattern, "\\") ||
                EF.Functions.ILike(x.FarmerCode, pattern, "\\") ||
                EF.Functions.ILike(x.FarmerName, pattern, "\\"));
        }
        if (excludePurchased == true)
            query = query.Where(x => !db.ProcurementItems.AsNoTracking().Any(line =>
                line.CompanyId == companyId && line.PlotSeasonId == x.Id &&
                db.Procurements.AsNoTracking().Any(receipt => receipt.Id == line.ProcurementId &&
                    receipt.CompanyId == companyId && receipt.Status == "COMMITTED")));
        var count = await query.CountAsync(ct);
        var sources = await query.OrderByDescending(x => x.StartsOn).ThenBy(x => x.SeasonId)
            .ThenBy(x => x.FarmerCode).ThenBy(x => x.PlotCode).ThenBy(x => x.Id)
            .Skip((currentPage - 1) * size).Take(size).ToArrayAsync(ct);
        var ids = sources.Select(x => x.Id).ToArray();
        var milestoneRows = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == companyId && ids.Contains(x.PlotSeasonId))
            .OrderByDescending(x => x.Revision).ToArrayAsync(ct);
        var latest = milestoneRows.GroupBy(x => (x.PlotSeasonId, x.Kind))
            .ToDictionary(x => x.Key, x => x.First().Date);
        var schedules = milestoneRows.Where(x => CropScheduleEndpoints.IsScheduleKind(x.Kind))
            .GroupBy(x => x.PlotSeasonId).ToDictionary(x => x.Key, x => x.First());
        DateOnly? Date(Guid id, string kind) => latest.TryGetValue((id, kind), out var value) ? value : null;
        var sprays = await CurrentSprayDeclarations.Query(db).AsNoTracking().Where(x => x.CompanyId == companyId && ids.Contains(x.PlotSeasonId))
            .Select(x => new { x.PlotSeasonId, x.AppliedOn }).ToArrayAsync(ct);
        var receipts = await (from item in db.ProcurementItems.AsNoTracking()
            join receipt in db.Procurements.AsNoTracking() on item.ProcurementId equals receipt.Id
            where item.CompanyId == companyId && receipt.CompanyId == companyId &&
                ids.Contains(item.PlotSeasonId) && receipt.Status == "COMMITTED"
            select new { item.PlotSeasonId, receipt.Code, receipt.ReceivedAt }).ToArrayAsync(ct);
        var reviews = await db.PreharvestReviews.AsNoTracking().Where(x => x.CompanyId == companyId && ids.Contains(x.PlotSeasonId))
            .OrderByDescending(x => x.ReviewedAt).Select(x => new { x.PlotSeasonId, x.Status, x.ReviewedAt }).ToArrayAsync(ct);
        var items = sources.Select(source =>
        {
            var sourceSprays = sprays.Where(x => x.PlotSeasonId == source.Id).ToArray();
            var sourceReceipts = receipts.Where(x => x.PlotSeasonId == source.Id).ToArray();
            var actual = Date(source.Id, "HARVEST_REPORTED");
            var planned = Date(source.Id, "PLANNED_HARVEST");
            var schedule = schedules.GetValueOrDefault(source.Id);
            var appointment = schedule is null ? Date(source.Id, "PLANNED_PROCUREMENT") :
                schedule.Kind == "PROCUREMENT_CONFIRMED" ? schedule.Date : (DateOnly?)null;
            var review = reviews.FirstOrDefault(x => x.PlotSeasonId == source.Id);
            var purchasedOn = sourceReceipts.Length == 0 ? (DateOnly?)null : sourceReceipts
                .Select(x => DateOnly.FromDateTime(x.ReceivedAt.ToOffset(TimeSpan.FromHours(7)).DateTime)).Max();
            return new { plotSeasonId = source.Id, source.SeasonId, source.PlotCode, source.FarmerCode, source.FarmerName,
                source.SeasonName, source.StartsOn, source.EndsOn, sownOn = Date(source.Id, "SOWN"),
                plannedHarvestOn = planned, reportedHarvestOn = actual, plannedProcurementOn = appointment,
                scheduleStatus = schedule?.Kind[12..] ?? (appointment.HasValue ? "LEGACY" : "NONE"),
                scheduleDate = schedule?.Date ?? appointment, scheduleRevision = schedule?.Revision ?? 0,
                lastSprayOn = sourceSprays.Length == 0 ? (DateOnly?)null : sourceSprays.Max(x => x.AppliedOn),
                sprayCount = sourceSprays.Length, purchasedOn, procurementCount = sourceReceipts.Length,
                recordedReviewStatus = review?.Status,
                status = purchasedOn.HasValue ? "PURCHASED" : actual.HasValue ? "HARVESTED_REPORTED" :
                    planned.HasValue ? "HARVEST_PLANNED" : "GROWING",
                attention = appointment.HasValue && actual.HasValue && appointment < actual ? "APPOINTMENT_BEFORE_HARVEST" :
                    !planned.HasValue && !actual.HasValue ? "HARVEST_DATE_MISSING" :
                    review is null ? "SCREENING_NOT_RECORDED" : null };
        }).ToArray();
        return Results.Ok(new { items, page = currentPage, pageSize = size, totalCount = count,
            hasMore = (long)currentPage * size < count, from = start, to = end });
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal principal, ICurrentAccess access,
        AppDbContext db, CancellationToken ct)
    {
        var scope = await ScopeAsync(id, principal, access, db, ct);
        if (scope is null) return Results.NotFound();
        var rows = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId && x.PlotSeasonId == id)
            .OrderBy(x => x.Kind).ThenByDescending(x => x.Revision).ToArrayAsync(ct);
        var schedule = rows.Where(x => CropScheduleEndpoints.IsScheduleKind(x.Kind))
            .OrderByDescending(x => x.Revision).FirstOrDefault();
        var current = rows.Where(x => !CropScheduleEndpoints.IsScheduleKind(x.Kind) &&
            (x.Kind != "PLANNED_PROCUREMENT" || schedule is null))
            .GroupBy(x => x.Kind).Select(g => g.First()).ToArray();
        var sprays = await CurrentSprayDeclarations.Query(db).AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId && x.PlotSeasonId == id)
            .Select(x => new { x.Id, x.AppliedOn, x.TreatedAreaHa, x.EvidenceRef }).ToArrayAsync(ct);
        var sprayIds = sprays.Select(x => x.Id).ToArray();
        var sprayItems = await db.SprayItems.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId && sprayIds.Contains(x.DeclarationId))
            .Select(x => new { x.Id, x.DeclarationId, x.ProductName, x.SubstanceId, x.AppliedAmount, x.AppliedUnit }).ToArrayAsync(ct);
        var itemIds = sprayItems.Select(x => x.Id).ToArray();
        var ingredients = await db.SprayItemIngredients.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId && itemIds.Contains(x.SprayItemId))
            .Select(x => new { x.SprayItemId, x.SubstanceId }).ToArrayAsync(ct);
        var substanceIds = sprayItems.Where(x => x.SubstanceId.HasValue).Select(x => x.SubstanceId!.Value)
            .Concat(ingredients.Select(x => x.SubstanceId)).Distinct().ToArray();
        var substanceNames = await db.ActiveSubstances.AsNoTracking().Where(x => substanceIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var targetMarketId = await db.PlotSeasons.AsNoTracking().Where(x => x.Id == id && x.CompanyId == scope.Value.CompanyId)
            .Select(x => x.TargetMarketId).SingleAsync(ct);
        var productNames = sprayItems.Where(x => !string.IsNullOrWhiteSpace(x.ProductName))
            .Select(x => x.ProductName!.Trim().ToLowerInvariant()).Distinct().ToArray();
        var catalogProducts = targetMarketId.HasValue
            ? await db.PesticideProducts.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId &&
                x.MarketId == targetMarketId && productNames.Contains(x.Name.ToLower()))
                .Select(x => new { x.Id, x.Name }).ToArrayAsync(ct)
            : [];
        var catalogIds = catalogProducts.Select(x => x.Id).ToArray();
        var catalogUses = await db.PesticideProductUses.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId && catalogIds.Contains(x.ProductId))
            .Select(x => new { x.ProductId, x.PhiDays, x.PhiSimulated }).ToArrayAsync(ct);
        var receipts = await (from item in db.ProcurementItems.AsNoTracking()
            join receipt in db.Procurements.AsNoTracking() on item.ProcurementId equals receipt.Id
            where item.CompanyId == scope.Value.CompanyId && receipt.CompanyId == scope.Value.CompanyId &&
                item.PlotSeasonId == id && receipt.Status == "COMMITTED"
            select new { receipt.Id, receipt.Code, receipt.ReceivedAt, item.HarvestedOn, item.LineNo }).ToArrayAsync(ct);
        var recorderIds = current.Select(x => x.RecordedBy).Distinct().ToArray();
        var recorderRoles = await db.Users.AsNoTracking().Where(x => recorderIds.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Role, ct);
        var events = new List<CropCalendarEvent>();
        foreach (var row in current)
        {
            var purchasingRecorded = recorderRoles.GetValueOrDefault(row.RecordedBy) == Roles.PurchasingStaff;
            events.Add(new CropCalendarEvent(row.Kind, row.Date, row.Kind switch {
                "SOWN" => "Sowing reported", "PLANNED_HARVEST" => "Planned harvest",
                "HARVEST_REPORTED" => purchasingRecorded ? "Harvest recorded" : "Harvest reported by Farmer",
                _ => "Planned procurement" },
                row.Kind == "PLANNED_PROCUREMENT" ? "Purchasing plan" :
                    purchasingRecorded ? "Crop milestone" : "Farmer declaration",
                row.EvidenceRef, SourceId: row.Id));
        }
        if (schedule is not null && schedule.Kind != "PROCUREMENT_CANCELLED")
            events.Add(new CropCalendarEvent(schedule.Kind == "PROCUREMENT_CONFIRMED"
                ? "PLANNED_PROCUREMENT" : "PROCUREMENT_PROPOSAL", schedule.Date,
                schedule.Kind == "PROCUREMENT_CONFIRMED" ? "Confirmed procurement appointment" :
                    "Procurement date awaiting confirmation", "Procurement coordination", SourceId: schedule.Id));
        var phiWindows = new List<(string Product, DateOnly EndsOn, bool Simulated)>();
        foreach (var spray in sprays)
        {
            var itemsForSpray = sprayItems.Where(x => x.DeclarationId == spray.Id).ToArray();
            var products = itemsForSpray.Select(item =>
            {
                var substanceIdsForItem = ingredients.Where(x => x.SprayItemId == item.Id).Select(x => x.SubstanceId).ToArray();
                if (substanceIdsForItem.Length == 0 && item.SubstanceId.HasValue) substanceIdsForItem = [item.SubstanceId.Value];
                var names = substanceIdsForItem.Where(substanceNames.ContainsKey).Select(x => substanceNames[x]).Distinct().ToArray();
                var name = string.IsNullOrWhiteSpace(item.ProductName) ? names.FirstOrDefault() ?? "Unknown product" : item.ProductName.Trim();
                var matches = catalogProducts.Where(x => string.Equals(x.Name, item.ProductName?.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
                var uses = matches.Length == 1 ? catalogUses.Where(x => x.ProductId == matches[0].Id).ToArray() : [];
                var phiDays = uses.Length > 0 && uses.All(x => x.PhiDays.HasValue) ? uses.Max(x => x.PhiDays) : null;
                var phiSimulated = uses.Any(x => x.PhiSimulated);
                var note = !targetMarketId.HasValue ? "Target market is not set; PHI cannot be matched." :
                    matches.Length != 1 ? "No unambiguous PHI reference matches this product and target market." :
                    phiDays is null ? "PHI is missing from the product reference." :
                    phiSimulated ? "Demo PHI reference; verify the actual product label." : "Catalog PHI reference; verify the actual product label.";
                return new CropCalendarSprayProduct(name, item.AppliedAmount, item.AppliedUnit, names,
                    phiDays, phiSimulated, phiDays.HasValue ? spray.AppliedOn.AddDays(phiDays.Value) : null, note);
            }).ToArray();
            var summary = products.Length == 0 ? "Đã phun (chưa rõ thuốc)" : "Phun " +
                string.Join("; ", products.Select(x => $"{x.Name} · {x.AppliedAmount?.ToString("0.###", CultureInfo.InvariantCulture) ?? "chưa ghi lượng"} {x.AppliedUnit ?? ""} · PHI {(x.PhiDays.HasValue ? $"{x.PhiDays} ngày{(x.PhiSimulated ? " (demo)" : "")}" : "chưa có")}"));
            events.Add(new CropCalendarEvent("SPRAY", spray.AppliedOn, summary, "Recorded spray declaration",
                spray.EvidenceRef, spray.TreatedAreaHa, products, spray.Id));
            foreach (var (product, itemId) in products.Zip(itemsForSpray.Select(x => x.Id))
                .Where(x => x.First.EarliestHarvestOn.HasValue))
            {
                var endsOn = product.EarliestHarvestOn!.Value;
                phiWindows.Add((product.Name, endsOn, product.PhiSimulated));
                events.Add(new CropCalendarEvent("PHI_END", endsOn,
                    $"Hết PHI tham khảo: {product.Name} · {product.PhiDays} ngày{(product.PhiSimulated ? " (demo)" : "")}",
                    "Product catalog reference", SourceId: itemId));
            }
        }
        foreach (var receipt in receipts)
        {
            if (receipt.HarvestedOn is { } harvested)
                events.Add(new CropCalendarEvent("HARVEST_ON_PRC", harvested, "Harvest date recorded on PRC", "Purchasing receipt", receipt.Code, SourceId: receipt.Id));
            var purchasedOn = DateOnly.FromDateTime(receipt.ReceivedAt.ToOffset(TimeSpan.FromHours(7)).DateTime);
            events.Add(new CropCalendarEvent("PROCUREMENT", purchasedOn, "Paddy procurement", "Committed PRC", receipt.Code, SourceId: receipt.Id));
        }
        var reported = current.FirstOrDefault(x => x.Kind == "HARVEST_REPORTED")?.Date;
        var warnings = receipts.Where(x => reported.HasValue && x.HarvestedOn.HasValue && x.HarvestedOn != reported)
            .Select(x => $"Farmer harvest date differs from {x.Code} line {x.LineNo}; Purchasing must resolve the discrepancy.")
            .Distinct().ToList();
        if (reported.HasValue && sprays.Any(x => x.AppliedOn > reported.Value))
            warnings.Add("An accepted pesticide application is dated after the Farmer-reported harvest.");
        foreach (var milestone in current.Where(x => x.Kind is "PLANNED_HARVEST" or "HARVEST_REPORTED"))
            foreach (var window in phiWindows.Where(x => milestone.Date < x.EndsOn))
                warnings.Add($"{(milestone.Kind == "PLANNED_HARVEST" ? "Ngày dự kiến thu hoạch" : "Ngày đã thu hoạch Farmer khai")} {milestone.Date:dd/MM/yyyy} sớm hơn mốc hết PHI tham khảo {window.EndsOn:dd/MM/yyyy} của {window.Product}{(window.Simulated ? " (demo)" : "")}. Cần kiểm tra trước khi thu mua.");
        if (reported.HasValue && receipts.Any(x => DateOnly.FromDateTime(x.ReceivedAt.ToOffset(TimeSpan.FromHours(7)).DateTime) < reported.Value))
            warnings.Add("A PRC was recorded before the Farmer-reported harvest date.");
        var status = receipts.Length > 0 ? "PURCHASED" : reported.HasValue ? "HARVESTED_REPORTED"
            : current.Any(x => x.Kind == "PLANNED_HARVEST") ? "HARVEST_PLANNED"
            : current.Any(x => x.Kind == "SOWN") ? "GROWING" : "NOT_STARTED";
        return Results.Ok(new { scope.Value.PlotSeasonId, scope.Value.PlotCode, scope.Value.SeasonName,
            scope.Value.FarmerCode, scope.Value.CompanyId, status,
            startsOn = scope.Value.SeasonStartsOn, endsOn = scope.Value.SeasonEndsOn,
            canRecordFarmerDates = scope.Value.Role == Roles.Farmer,
            canRecordCropDates = scope.Value.Role is Roles.Farmer or Roles.PurchasingStaff,
            canPlanProcurement = scope.Value.Role == Roles.PurchasingStaff,
            milestones = current.Select(x => new CropMilestoneView(x.Kind, x.Date, x.Revision, x.EvidenceRef, x.RecordedBy, x.RecordedAt)),
            events = events.DistinctBy(x => (x.Kind, x.Date, x.SourceId))
                .OrderBy(x => x.Date).ThenBy(x => x.Kind).ThenBy(x => x.SourceId).ToArray(),
            warnings = warnings.ToArray() });
    }

    private static async Task<IResult> RecordAsync(Guid id, CropMilestoneInput input, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var scope = await ScopeAsync(id, principal, access, db, ct);
        if (scope is null) return Results.NotFound();
        var kind = input.Kind?.Trim().ToUpperInvariant() ?? "";
        var farmerKind = kind is "SOWN" or "PLANNED_HARVEST" or "HARVEST_REPORTED";
        if (farmerKind && scope.Value.Role is not (Roles.Farmer or Roles.PurchasingStaff) ||
            kind == "PLANNED_PROCUREMENT" && scope.Value.Role != Roles.PurchasingStaff)
            return Results.Forbid();
        if (!farmerKind && kind != "PLANNED_PROCUREMENT" || input.Date == default || input.ExpectedRevision < 0 ||
            input.EvidenceRef?.Trim().Length > 500)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["milestone"] = ["Provide a valid date, milestone kind, revision and evidence reference."] });
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).DateTime);
        if (kind is "SOWN" or "HARVEST_REPORTED" && input.Date > today)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["date"] = ["An actual event cannot be in the future."] });
        if (kind != "PLANNED_PROCUREMENT" && (input.Date < scope.Value.SeasonStartsOn || input.Date > scope.Value.SeasonEndsOn))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["date"] = ["Crop date must fall within the registered crop season."] });
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var latest = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId &&
            x.PlotSeasonId == id && x.Kind == kind).OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
        if ((latest?.Revision ?? 0) != input.ExpectedRevision)
            return Results.Problem(statusCode: 412, title: "Crop date changed. Reload the calendar before saving.");
        var sown = kind == "SOWN" ? input.Date : await db.CropMilestones.AsNoTracking()
            .Where(x => x.CompanyId == scope.Value.CompanyId && x.PlotSeasonId == id && x.Kind == "SOWN")
            .OrderByDescending(x => x.Revision).Select(x => (DateOnly?)x.Date).FirstOrDefaultAsync(ct);
        if (sown.HasValue && (kind is "PLANNED_HARVEST" or "HARVEST_REPORTED") && input.Date < sown.Value)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["date"] = ["Harvest cannot precede sowing."] });
        if (kind == "SOWN")
        {
            var harvests = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId &&
                x.PlotSeasonId == id && (x.Kind == "PLANNED_HARVEST" || x.Kind == "HARVEST_REPORTED"))
                .GroupBy(x => x.Kind).Select(g => g.OrderByDescending(x => x.Revision).First().Date).ToArrayAsync(ct);
            if (harvests.Any(x => x < input.Date))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["date"] = ["Sowing cannot follow a recorded harvest date."] });
        }
        if (latest is not null && latest.Date == input.Date && latest.EvidenceRef == input.EvidenceRef?.Trim())
            return Results.Ok(new CropMilestoneView(latest.Kind, latest.Date, latest.Revision, latest.EvidenceRef, latest.RecordedBy, latest.RecordedAt));
        var row = new CropMilestone { Id = Guid.NewGuid(), CompanyId = scope.Value.CompanyId,
            PlotSeasonId = id, Kind = kind, Date = input.Date, Revision = (latest?.Revision ?? 0) + 1,
            EvidenceRef = input.EvidenceRef?.Trim(), RecordedBy = scope.Value.ActorId, RecordedAt = clock.GetUtcNow() };
        db.CropMilestones.Add(row);
        await db.SaveChangesAsync(ct);
        if (scope.Value.Role == Roles.Farmer && kind is "PLANNED_HARVEST" or "HARVEST_REPORTED")
        {
            await CaptureNotificationEndpoints.AddForMilestoneAsync(db, row, scope.Value.Role, scope.Value.PlotCode, ct);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new CropMilestoneView(row.Kind, row.Date, row.Revision, row.EvidenceRef, row.RecordedBy, row.RecordedAt));
    }

    internal static async Task<(Guid PlotSeasonId, Guid CompanyId, Guid ActorId, string Role, string PlotCode,
        string SeasonName, string FarmerCode, DateOnly SeasonStartsOn, DateOnly SeasonEndsOn)?> ScopeAsync(Guid plotSeasonId, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var user = await access.GetActiveActorAsync(ct);
        if (user is null) return null;
        var actorId = user.Id;
        var source = await (from ps in db.PlotSeasons.AsNoTracking()
            join plot in db.Plots.AsNoTracking() on new { ps.CompanyId, Id = ps.PlotId } equals new { plot.CompanyId, plot.Id }
            join season in db.CropSeasons.AsNoTracking() on new { ps.CompanyId, Id = ps.SeasonId } equals new { season.CompanyId, season.Id }
            join farmer in db.Farmers.AsNoTracking() on new { plot.CompanyId, Id = plot.FarmerId } equals new { farmer.CompanyId, farmer.Id }
            where ps.Id == plotSeasonId
            select new { ps.Id, ps.CompanyId, FarmerId = farmer.Id, PlotCode = plot.Code, SeasonName = season.Name,
                FarmerCode = farmer.Code, SeasonStartsOn = season.StartsOn, SeasonEndsOn = season.EndsOn }).SingleOrDefaultAsync(ct);
        if (source is null) return null;
        if (user.Role == Roles.Farmer && user.OrganizationId is null)
        {
            var allowed = await (from link in db.Set<FarmerAccessLink>().AsNoTracking()
                join assignment in db.Set<FarmerPlotSeasonAssignment>().AsNoTracking() on link.Id equals assignment.AccessLinkId
                where link.UserId == actorId && link.CompanyId == source.CompanyId && link.FarmerId == source.FarmerId &&
                    link.Status == "ACTIVE" && assignment.CompanyId == source.CompanyId &&
                    assignment.PlotSeasonId == source.Id && assignment.Status == "ACTIVE"
                select assignment.Id).AnyAsync(ct);
            if (!allowed) return null;
        }
        else if (user.Role is Roles.PurchasingStaff or Roles.CustomerManager && user.OrganizationId == source.CompanyId)
        {
            if (!await access.CanAccessOrganizationAsync(source.CompanyId, ct)) return null;
        }
        else return null;
        return (source.Id, source.CompanyId, actorId, user.Role, source.PlotCode, source.SeasonName, source.FarmerCode,
            source.SeasonStartsOn, source.SeasonEndsOn);
    }
}
