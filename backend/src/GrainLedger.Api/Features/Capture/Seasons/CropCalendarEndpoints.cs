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
    IReadOnlyList<CropCalendarSprayProduct>? SprayProducts = null);
public sealed record CropCalendarSprayProduct(string Name, decimal? AppliedAmount, string? AppliedUnit,
    string[] ActiveSubstances, int? PhiDays, bool PhiSimulated, DateOnly? EarliestHarvestOn,
    string PhiNote);

public static class CropCalendarEndpoints
{
    public static IEndpointRouteBuilder MapCropCalendarEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/crop-calendar/overview", OverviewAsync).RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().WithTags("Crop calendar");
        var group = endpoints.MapGroup("/api/crop-calendar/plot-seasons").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Crop calendar");
        group.MapGet("/{id:guid}", GetAsync);
        group.MapPost("/{id:guid}/milestones", RecordAsync);
        return endpoints;
    }

    private static async Task<IResult> OverviewAsync(DateOnly? from, DateOnly? to, string? q,
        int? page, int? pageSize, ClaimsPrincipal principal, ICurrentAccess access, AppDbContext db,
        TimeProvider clock, CancellationToken ct)
    {
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId)) return Results.Forbid();
        var user = await db.Users.AsNoTracking().Where(x => x.Id == actorId && x.IsActive)
            .Select(x => new { x.Role, x.OrganizationId }).SingleOrDefaultAsync(ct);
        if (user?.Role is not (Roles.PurchasingStaff or Roles.CustomerManager) ||
            user.OrganizationId is not { } companyId || !await access.CanAccessOrganizationAsync(companyId, ct))
            return Results.Forbid();
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).DateTime);
        var start = from ?? new DateOnly(today.Year, today.Month, 1);
        var end = to ?? start.AddMonths(1).AddDays(-1);
        var currentPage = page ?? 1; var size = pageSize ?? 30;
        if (start > end || end.DayNumber - start.DayNumber > 366 || currentPage < 1 || size is < 1 or > 100 || q?.Length > 100)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["range"] = ["Use a valid range up to one year, page and search text."] });
        var query = from ps in db.PlotSeasons.AsNoTracking()
            join plot in db.Plots.AsNoTracking() on new { ps.CompanyId, Id = ps.PlotId } equals new { plot.CompanyId, plot.Id }
            join farmer in db.Farmers.AsNoTracking() on new { plot.CompanyId, Id = plot.FarmerId } equals new { farmer.CompanyId, farmer.Id }
            join season in db.CropSeasons.AsNoTracking() on new { ps.CompanyId, Id = ps.SeasonId } equals new { season.CompanyId, season.Id }
            where ps.CompanyId == companyId && season.StartsOn <= end && season.EndsOn >= start
            select new { ps.Id, PlotCode = plot.Code, FarmerCode = farmer.Code, FarmerName = farmer.Name,
                SeasonName = season.Name, season.StartsOn, season.EndsOn };
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(x => EF.Functions.ILike(x.PlotCode, pattern, "\\") ||
                EF.Functions.ILike(x.FarmerCode, pattern, "\\") ||
                EF.Functions.ILike(x.FarmerName, pattern, "\\"));
        }
        var count = await query.CountAsync(ct);
        var sources = await query.OrderBy(x => x.FarmerCode).ThenBy(x => x.PlotCode)
            .Skip((currentPage - 1) * size).Take(size).ToArrayAsync(ct);
        var ids = sources.Select(x => x.Id).ToArray();
        var milestoneRows = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == companyId && ids.Contains(x.PlotSeasonId))
            .OrderByDescending(x => x.Revision).ToArrayAsync(ct);
        var latest = milestoneRows.GroupBy(x => (x.PlotSeasonId, x.Kind))
            .ToDictionary(x => x.Key, x => x.First().Date);
        DateOnly? Date(Guid id, string kind) => latest.TryGetValue((id, kind), out var value) ? value : null;
        var sprays = await db.SprayDeclarations.AsNoTracking().Where(x => x.CompanyId == companyId && ids.Contains(x.PlotSeasonId))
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
            var appointment = Date(source.Id, "PLANNED_PROCUREMENT");
            var review = reviews.FirstOrDefault(x => x.PlotSeasonId == source.Id);
            var purchasedOn = sourceReceipts.Length == 0 ? (DateOnly?)null : sourceReceipts
                .Select(x => DateOnly.FromDateTime(x.ReceivedAt.ToOffset(TimeSpan.FromHours(7)).DateTime)).Max();
            return new { plotSeasonId = source.Id, source.PlotCode, source.FarmerCode, source.FarmerName,
                source.SeasonName, source.StartsOn, source.EndsOn, sownOn = Date(source.Id, "SOWN"),
                plannedHarvestOn = planned, reportedHarvestOn = actual, plannedProcurementOn = appointment,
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
        var current = rows.GroupBy(x => x.Kind).Select(g => g.First()).ToArray();
        var sprays = await db.SprayDeclarations.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId && x.PlotSeasonId == id)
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
            select new { receipt.Code, receipt.ReceivedAt, item.HarvestedOn, item.LineNo }).ToArrayAsync(ct);
        var events = new List<CropCalendarEvent>();
        foreach (var row in current)
            events.Add(new CropCalendarEvent(row.Kind, row.Date, row.Kind switch {
                "SOWN" => "Sowing reported", "PLANNED_HARVEST" => "Planned harvest",
                "HARVEST_REPORTED" => "Harvest reported by Farmer", _ => "Planned procurement" },
                row.Kind == "PLANNED_PROCUREMENT" ? "Purchasing plan" : "Farmer declaration", row.EvidenceRef));
        var phiWindows = new List<(string Product, DateOnly EndsOn, bool Simulated)>();
        foreach (var spray in sprays)
        {
            var products = sprayItems.Where(x => x.DeclarationId == spray.Id).Select(item =>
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
                spray.EvidenceRef, spray.TreatedAreaHa, products));
            foreach (var product in products.Where(x => x.EarliestHarvestOn.HasValue))
            {
                var endsOn = product.EarliestHarvestOn!.Value;
                phiWindows.Add((product.Name, endsOn, product.PhiSimulated));
                events.Add(new CropCalendarEvent("PHI_END", endsOn,
                    $"Hết PHI tham khảo: {product.Name} · {product.PhiDays} ngày{(product.PhiSimulated ? " (demo)" : "")}",
                    "Product catalog reference"));
            }
        }
        foreach (var receipt in receipts)
        {
            if (receipt.HarvestedOn is { } harvested)
                events.Add(new CropCalendarEvent("HARVEST_ON_PRC", harvested, "Harvest date recorded on PRC", "Purchasing receipt", receipt.Code));
            var purchasedOn = DateOnly.FromDateTime(receipt.ReceivedAt.ToOffset(TimeSpan.FromHours(7)).DateTime);
            events.Add(new CropCalendarEvent("PROCUREMENT", purchasedOn, "Paddy procurement", "Committed PRC", receipt.Code));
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
            canRecordFarmerDates = scope.Value.Role == Roles.Farmer,
            canPlanProcurement = scope.Value.Role == Roles.PurchasingStaff,
            milestones = current.Select(x => new CropMilestoneView(x.Kind, x.Date, x.Revision, x.EvidenceRef, x.RecordedBy, x.RecordedAt)),
            events = events.OrderBy(x => x.Date).ThenBy(x => x.Kind).ToArray(), warnings = warnings.ToArray() });
    }

    private static async Task<IResult> RecordAsync(Guid id, CropMilestoneInput input, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var scope = await ScopeAsync(id, principal, access, db, ct);
        if (scope is null) return Results.NotFound();
        var kind = input.Kind?.Trim().ToUpperInvariant() ?? "";
        var farmerKind = kind is "SOWN" or "PLANNED_HARVEST" or "HARVEST_REPORTED";
        if (farmerKind && scope.Value.Role != Roles.Farmer || kind == "PLANNED_PROCUREMENT" && scope.Value.Role != Roles.PurchasingStaff)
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
        await tx.CommitAsync(ct);
        return Results.Ok(new CropMilestoneView(row.Kind, row.Date, row.Revision, row.EvidenceRef, row.RecordedBy, row.RecordedAt));
    }

    private static async Task<(Guid PlotSeasonId, Guid CompanyId, Guid ActorId, string Role, string PlotCode,
        string SeasonName, string FarmerCode, DateOnly SeasonStartsOn, DateOnly SeasonEndsOn)?> ScopeAsync(Guid plotSeasonId, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId)) return null;
        var user = await db.Users.AsNoTracking().Where(x => x.Id == actorId && x.IsActive)
            .Select(x => new { x.Role, x.OrganizationId }).SingleOrDefaultAsync(ct);
        if (user is null) return null;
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
