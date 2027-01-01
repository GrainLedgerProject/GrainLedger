using GrainLedger.Api.Features.Identity;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

public static class CaptureNotificationEndpoints
{
    public static IEndpointRouteBuilder MapCaptureNotificationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/capture/notifications", ListAsync).RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().WithTags("Capture notifications");
        endpoints.MapPost("/api/capture/notifications/{id:guid}/read", ReadAsync).RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().WithTags("Capture notifications");
        return endpoints;
    }

    internal static async Task AddForMilestoneAsync(AppDbContext db, CropMilestone milestone,
        string actorRole, string plotCode, CancellationToken ct)
    {
        var toFarmer = actorRole == Roles.PurchasingStaff &&
            milestone.Kind is "PROCUREMENT_PROPOSED" or "PROCUREMENT_CONFIRMED" or "PROCUREMENT_CANCELLED";
        var toPurchasing = actorRole == Roles.Farmer &&
            milestone.Kind is "PROCUREMENT_COUNTERED" or "PROCUREMENT_CONFIRMED" or "PROCUREMENT_CANCELLED" or
                "PLANNED_HARVEST" or "HARVEST_REPORTED";
        if (!toFarmer && !toPurchasing) return;
        Guid[] recipients;
        if (toFarmer)
        {
            recipients = await (from link in db.Set<FarmerAccessLink>().AsNoTracking()
                join assignment in db.Set<FarmerPlotSeasonAssignment>().AsNoTracking() on link.Id equals assignment.AccessLinkId
                join plotSeason in db.PlotSeasons.AsNoTracking() on assignment.PlotSeasonId equals plotSeason.Id
                join plot in db.Plots.AsNoTracking() on plotSeason.PlotId equals plot.Id
                join user in db.Users.AsNoTracking() on link.UserId equals user.Id
                where assignment.PlotSeasonId == milestone.PlotSeasonId &&
                    link.CompanyId == milestone.CompanyId && assignment.CompanyId == milestone.CompanyId &&
                    plotSeason.CompanyId == milestone.CompanyId && plot.CompanyId == milestone.CompanyId &&
                    link.FarmerId == plot.FarmerId && link.Status == "ACTIVE" && assignment.Status == "ACTIVE" &&
                    user.IsActive && user.Role == Roles.Farmer
                select user.Id).Distinct().ToArrayAsync(ct);
        }
        else
        {
            recipients = await db.Users.AsNoTracking().Where(x => x.IsActive &&
                x.OrganizationId == milestone.CompanyId && x.Role == Roles.PurchasingStaff)
                .Select(x => x.Id).ToArrayAsync(ct);
        }
        var message = milestone.Kind switch
        {
            "PROCUREMENT_PROPOSED" => $"{plotCode}: Purchasing đề xuất đến nhận lúa ngày {milestone.Date:dd/MM/yyyy}.",
            "PROCUREMENT_COUNTERED" => $"{plotCode}: Farmer đề nghị đổi ngày nhận lúa thành {milestone.Date:dd/MM/yyyy}.",
            "PROCUREMENT_CONFIRMED" => $"{plotCode}: Hai bên đã xác nhận ngày nhận lúa {milestone.Date:dd/MM/yyyy}.",
            "PROCUREMENT_CANCELLED" => $"{plotCode}: Lịch nhận lúa ngày {milestone.Date:dd/MM/yyyy} đã bị hủy.",
            "PLANNED_HARVEST" => $"{plotCode}: Farmer cập nhật dự kiến thu hoạch ngày {milestone.Date:dd/MM/yyyy}.",
            _ => $"{plotCode}: Farmer báo đã thu hoạch ngày {milestone.Date:dd/MM/yyyy}."
        };
        db.CaptureNotifications.AddRange(recipients.Where(x => x != milestone.RecordedBy).Select(userId =>
            new CaptureNotification { Id = Guid.NewGuid(), CompanyId = milestone.CompanyId,
                RecipientUserId = userId, PlotSeasonId = milestone.PlotSeasonId,
                SourceMilestoneId = milestone.Id, Kind = milestone.Kind, Message = message,
                CreatedAt = milestone.RecordedAt }));
    }

    private static async Task<IQueryable<CaptureNotification>?> ScopedAsync(ICurrentAccess access,
        AppDbContext db, CancellationToken ct)
    {
        var actor = await access.GetActiveActorAsync(ct);
        if (actor is null) return null;
        var query = db.CaptureNotifications.Where(x => x.RecipientUserId == actor.Id);
        if (actor.Role == Roles.Farmer && actor.OrganizationId is null)
        {
            var assigned = from link in db.Set<FarmerAccessLink>().AsNoTracking()
                join assignment in db.Set<FarmerPlotSeasonAssignment>().AsNoTracking() on link.Id equals assignment.AccessLinkId
                join plotSeason in db.PlotSeasons.AsNoTracking() on assignment.PlotSeasonId equals plotSeason.Id
                join plot in db.Plots.AsNoTracking() on plotSeason.PlotId equals plot.Id
                where link.UserId == actor.Id && link.CompanyId == plotSeason.CompanyId &&
                    assignment.CompanyId == plotSeason.CompanyId && assignment.PlotSeasonId == plotSeason.Id &&
                    plot.CompanyId == plotSeason.CompanyId && link.FarmerId == plot.FarmerId &&
                    link.Status == "ACTIVE" && assignment.Status == "ACTIVE"
                select plotSeason.Id;
            query = query.Where(x => assigned.Contains(x.PlotSeasonId));
        }
        else if (actor.Role == Roles.PurchasingStaff && actor.OrganizationId is { } companyId)
            query = query.Where(x => x.CompanyId == companyId);
        else return null;
        return query;
    }

    private static async Task<IResult> ListAsync(int? page, int? pageSize, string? status, string? search,
        string? sortBy, string? sortDirection,
        ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var query = await ScopedAsync(access, db, ct);
        if (query is null) return Results.Forbid();
        var currentPage = page ?? 1;
        var size = pageSize ?? 20;
        if (currentPage < 1 || size is < 1 or > 100 || status is not (null or "READ" or "UNREAD") ||
            sortBy is not (null or "createdAt" or "readAt") || sortDirection is not (null or "asc" or "desc") ||
            search?.Length > 100 || (long)(currentPage - 1) * size > int.MaxValue)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["query"] = ["Invalid notification filter or page."] });
        if (status == "READ") query = query.Where(x => x.ReadAt != null);
        if (status == "UNREAD") query = query.Where(x => x.ReadAt == null);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(x => EF.Functions.ILike(x.Message, pattern, "\\"));
        }
        var count = await query.CountAsync(ct);
        var ordered = (sortBy, sortDirection) switch
        {
            ("readAt", "asc") => query.OrderBy(x => x.ReadAt).ThenBy(x => x.Id),
            ("readAt", _) => query.OrderByDescending(x => x.ReadAt).ThenByDescending(x => x.Id),
            (_, "asc") => query.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id),
            _ => query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id)
        };
        var items = await ordered.AsNoTracking()
            .Skip((currentPage - 1) * size).Take(size)
            .Select(x => new { x.Id, x.CompanyId, x.PlotSeasonId, x.Kind, x.Message, x.CreatedAt, x.ReadAt })
            .ToArrayAsync(ct);
        return Results.Ok(new { items, page = currentPage, pageSize = size, totalCount = count,
            hasMore = (long)currentPage * size < count });
    }

    private static async Task<IResult> ReadAsync(Guid id, ICurrentAccess access, AppDbContext db,
        TimeProvider clock, CancellationToken ct)
    {
        var query = await ScopedAsync(access, db, ct);
        if (query is null) return Results.Forbid();
        var notification = await query.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (notification is null) return Results.NotFound();
        if (notification.ReadAt is null)
        {
            notification.ReadAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }
        return Results.Ok(new { notification.Id, notification.ReadAt });
    }
}
