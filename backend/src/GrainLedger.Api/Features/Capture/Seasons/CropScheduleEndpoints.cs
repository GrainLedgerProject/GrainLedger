using System.Security.Claims;
using GrainLedger.Api.Features.Identity;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

public sealed record CropScheduleInput(string Action, DateOnly? Date, int ExpectedRevision);

public static class CropScheduleEndpoints
{
    private static readonly string[] Kinds =
        ["PROCUREMENT_PROPOSED", "PROCUREMENT_COUNTERED", "PROCUREMENT_CONFIRMED", "PROCUREMENT_CANCELLED"];
    internal static bool IsScheduleKind(string kind) => Kinds.Contains(kind);

    public static async Task<IResult> HarvestUpdatesAsync(Guid seasonId, ICurrentAccess access,
        AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var actor = await access.GetActiveActorAsync(ct);
        if (actor?.Role is not (Roles.PurchasingStaff or Roles.CustomerManager) ||
            actor.OrganizationId is not { } companyId) return Results.Forbid();
        if (!await db.CropSeasons.AsNoTracking().AnyAsync(x => x.Id == seasonId &&
            x.CompanyId == companyId && !x.IsDeleted, ct)) return Results.NotFound();
        var since = clock.GetUtcNow().AddDays(-14);
        var items = await (from milestone in db.CropMilestones.AsNoTracking()
            join ps in db.PlotSeasons.AsNoTracking() on new { milestone.CompanyId, Id = milestone.PlotSeasonId }
                equals new { ps.CompanyId, Id = ps.Id }
            join plot in db.Plots.AsNoTracking() on new { ps.CompanyId, Id = ps.PlotId }
                equals new { plot.CompanyId, Id = plot.Id }
            join farmer in db.Farmers.AsNoTracking() on new { plot.CompanyId, Id = plot.FarmerId }
                equals new { farmer.CompanyId, Id = farmer.Id }
            join recorder in db.Users.AsNoTracking() on milestone.RecordedBy equals recorder.Id
            where milestone.CompanyId == companyId && ps.SeasonId == seasonId && !ps.IsDeleted &&
                milestone.RecordedAt >= since && recorder.Role == Roles.Farmer &&
                (milestone.Kind == "PLANNED_HARVEST" || milestone.Kind == "HARVEST_REPORTED")
            orderby milestone.RecordedAt descending, milestone.Id descending
            select new { milestone.Id, milestone.PlotSeasonId, PlotCode = plot.Code,
                FarmerCode = farmer.Code, FarmerName = farmer.Name, milestone.Kind,
                milestone.Date, milestone.Revision, milestone.RecordedAt }).Take(20).ToArrayAsync(ct);
        return Results.Ok(new { items });
    }

    public static async Task<IResult> FarmerActionsAsync(ICurrentAccess access, AppDbContext db,
        TimeProvider clock, CancellationToken ct)
    {
        var actor = await access.GetActiveActorAsync(ct);
        if (actor?.Role != Roles.Farmer || actor.OrganizationId is not null) return Results.Forbid();
        var plots = await (from link in db.Set<FarmerAccessLink>().AsNoTracking()
            join assignment in db.Set<FarmerPlotSeasonAssignment>().AsNoTracking() on link.Id equals assignment.AccessLinkId
            join ps in db.PlotSeasons.AsNoTracking() on new { assignment.CompanyId, Id = assignment.PlotSeasonId }
                equals new { ps.CompanyId, ps.Id }
            join plot in db.Plots.AsNoTracking() on new { ps.CompanyId, Id = ps.PlotId }
                equals new { plot.CompanyId, plot.Id }
            where link.UserId == actor.Id && link.CompanyId == ps.CompanyId && link.FarmerId == plot.FarmerId &&
                link.Status == "ACTIVE" && assignment.Status == "ACTIVE" && !ps.IsDeleted
            select new { PlotSeasonId = ps.Id, ps.CompanyId, PlotCode = plot.Code }).Distinct().ToArrayAsync(ct);
        var ids = plots.Select(x => x.PlotSeasonId).ToArray();
        var rows = await db.CropMilestones.AsNoTracking().Where(x => ids.Contains(x.PlotSeasonId) &&
            (Kinds.Contains(x.Kind) || x.Kind == "PLANNED_HARVEST" || x.Kind == "HARVEST_REPORTED"))
            .OrderByDescending(x => x.Revision).ThenByDescending(x => x.RecordedAt).ToArrayAsync(ct);
        var purchased = await (from line in db.ProcurementItems.AsNoTracking()
            join receipt in db.Procurements.AsNoTracking() on new { line.CompanyId, Id = line.ProcurementId }
                equals new { receipt.CompanyId, Id = receipt.Id }
            where ids.Contains(line.PlotSeasonId) && receipt.Status == "COMMITTED"
            select line.PlotSeasonId).Distinct().ToArrayAsync(ct);
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).DateTime);
        var items = plots.Where(x => !purchased.Contains(x.PlotSeasonId)).SelectMany(plot =>
        {
            var own = rows.Where(x => x.CompanyId == plot.CompanyId && x.PlotSeasonId == plot.PlotSeasonId).ToArray();
            var schedule = own.Where(x => IsScheduleKind(x.Kind)).FirstOrDefault();
            var planned = own.Where(x => x.Kind == "PLANNED_HARVEST").FirstOrDefault();
            var reported = own.Any(x => x.Kind == "HARVEST_REPORTED");
            var result = new List<object>();
            if (schedule?.Kind == "PROCUREMENT_PROPOSED")
                result.Add(new { kind = "CONFIRM_APPOINTMENT", plot.PlotSeasonId, plot.PlotCode,
                    date = schedule.Date, revision = schedule.Revision });
            if (planned is not null && planned.Date <= today && !reported)
                result.Add(new { kind = "UPDATE_HARVEST", plot.PlotSeasonId, plot.PlotCode,
                    date = planned.Date, revision = planned.Revision });
            return result;
        }).ToArray();
        return Results.Ok(new { items });
    }

    public static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal principal, ICurrentAccess access,
        AppDbContext db, CancellationToken ct)
    {
        var scope = await CropCalendarEndpoints.ScopeAsync(id, principal, access, db, ct);
        if (scope is null) return Results.NotFound();
        var events = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId &&
            x.PlotSeasonId == id && Kinds.Contains(x.Kind))
            .OrderByDescending(x => x.Revision).ThenByDescending(x => x.RecordedAt).Take(20).ToArrayAsync(ct);
        var current = events.FirstOrDefault();
        var legacy = current is null ? await db.CropMilestones.AsNoTracking().Where(x =>
            x.CompanyId == scope.Value.CompanyId && x.PlotSeasonId == id && x.Kind == "PLANNED_PROCUREMENT")
            .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct) : null;
        return Results.Ok(new { plotSeasonId = id, status = current?.Kind[12..] ?? (legacy is null ? "NONE" : "LEGACY"),
            date = current?.Date ?? legacy?.Date, revision = current?.Revision ?? 0,
            updatedAt = current?.RecordedAt ?? legacy?.RecordedAt,
            updatedBy = current?.RecordedBy ?? legacy?.RecordedBy,
            canPropose = scope.Value.Role == Roles.PurchasingStaff,
            canCounter = scope.Value.Role == Roles.Farmer &&
                (current?.Kind is "PROCUREMENT_PROPOSED" or "PROCUREMENT_CONFIRMED"),
            canConfirm = scope.Value.Role == Roles.Farmer && current?.Kind == "PROCUREMENT_PROPOSED" ||
                scope.Value.Role == Roles.PurchasingStaff && current?.Kind == "PROCUREMENT_COUNTERED",
            canCancel = current is not null && current.Kind != "PROCUREMENT_CANCELLED" &&
                (scope.Value.Role == Roles.PurchasingStaff || scope.Value.Role == Roles.Farmer &&
                    (current.Kind is "PROCUREMENT_PROPOSED" or "PROCUREMENT_COUNTERED" or "PROCUREMENT_CONFIRMED")),
            history = events.Select(x => new { status = x.Kind[12..], x.Date, x.Revision, x.RecordedBy, x.RecordedAt }) });
    }

    public static async Task<IResult> RecordAsync(Guid id, CropScheduleInput input, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var scope = await CropCalendarEndpoints.ScopeAsync(id, principal, access, db, ct);
        if (scope is null) return Results.NotFound();
        var action = input.Action?.Trim().ToUpperInvariant() ?? "";
        if (action is not ("PROPOSE" or "COUNTER" or "CONFIRM" or "CANCEL") || input.ExpectedRevision < 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["action"] = ["Use PROPOSE, COUNTER, CONFIRM or CANCEL with the current revision."] });
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var current = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId &&
            x.PlotSeasonId == id && Kinds.Contains(x.Kind)).OrderByDescending(x => x.Revision)
            .FirstOrDefaultAsync(ct);
        if ((current?.Revision ?? 0) != input.ExpectedRevision)
            return Results.Problem(statusCode: 412, title: "Procurement schedule changed. Reload it before saving.");
        var allowed = action switch
        {
            "PROPOSE" => scope.Value.Role == Roles.PurchasingStaff,
            "COUNTER" => scope.Value.Role == Roles.Farmer &&
                (current?.Kind is "PROCUREMENT_PROPOSED" or "PROCUREMENT_CONFIRMED"),
            "CONFIRM" => scope.Value.Role == Roles.Farmer && current?.Kind == "PROCUREMENT_PROPOSED" ||
                scope.Value.Role == Roles.PurchasingStaff && current?.Kind == "PROCUREMENT_COUNTERED",
            "CANCEL" => current is not null && current.Kind != "PROCUREMENT_CANCELLED" &&
                (scope.Value.Role == Roles.PurchasingStaff || scope.Value.Role == Roles.Farmer &&
                    (current.Kind is "PROCUREMENT_PROPOSED" or "PROCUREMENT_COUNTERED" or "PROCUREMENT_CONFIRMED")),
            _ => false
        };
        if (!allowed) return Results.Forbid();
        var date = action is "PROPOSE" or "COUNTER" ? input.Date : current?.Date;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).DateTime);
        if (!date.HasValue || (action != "CANCEL" && date.Value < today) ||
            ((action is "CONFIRM" or "CANCEL") && input.Date.HasValue))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["date"] =
                ["The collection date must be today or later. Confirmation and cancellation use the current date."] });
        if (action != "CANCEL")
        {
            var harvest = await db.CropMilestones.AsNoTracking().Where(x => x.CompanyId == scope.Value.CompanyId &&
                x.PlotSeasonId == id && (x.Kind == "HARVEST_REPORTED" || x.Kind == "PLANNED_HARVEST"))
                .OrderByDescending(x => x.Revision).ToArrayAsync(ct);
            if (harvest.Length == 0)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["date"] =
                    ["Ask Farmer to record a planned or actual harvest date before arranging collection."] });
            var earliest = harvest.FirstOrDefault(x => x.Kind == "HARVEST_REPORTED")?.Date ??
                harvest.FirstOrDefault(x => x.Kind == "PLANNED_HARVEST")?.Date;
            if (earliest.HasValue && date.Value < earliest.Value)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["date"] =
                    ["The collection appointment cannot be before the latest harvest date. Record an earlier field visit separately."] });
        }
        var kind = action switch { "PROPOSE" => "PROCUREMENT_PROPOSED", "COUNTER" => "PROCUREMENT_COUNTERED",
            "CONFIRM" => "PROCUREMENT_CONFIRMED", _ => "PROCUREMENT_CANCELLED" };
        var row = new CropMilestone { Id = Guid.NewGuid(), CompanyId = scope.Value.CompanyId,
            PlotSeasonId = id, Kind = kind, Revision = (current?.Revision ?? 0) + 1,
            Date = date.Value, RecordedBy = scope.Value.ActorId, RecordedAt = clock.GetUtcNow() };
        db.CropMilestones.Add(row);
        await db.SaveChangesAsync(ct);
        await CaptureNotificationEndpoints.AddForMilestoneAsync(db, row, scope.Value.Role, scope.Value.PlotCode, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Results.Ok(new { plotSeasonId = id, status = kind[12..], row.Date, row.Revision,
            updatedAt = row.RecordedAt, updatedBy = row.RecordedBy });
    }
}
