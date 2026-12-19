using System.Security.Claims;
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
    string? Reference = null);

public static class CropCalendarEndpoints
{
    public static IEndpointRouteBuilder MapCropCalendarEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/crop-calendar/plot-seasons").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Crop calendar");
        group.MapGet("/{id:guid}", GetAsync);
        group.MapPost("/{id:guid}/milestones", RecordAsync);
        return endpoints;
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
            .Select(x => new { x.Id, x.AppliedOn }).ToArrayAsync(ct);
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
        events.AddRange(sprays.Select(x => new CropCalendarEvent("SPRAY", x.AppliedOn, "Recorded pesticide application", "Accepted Capture record", x.Id.ToString())));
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
