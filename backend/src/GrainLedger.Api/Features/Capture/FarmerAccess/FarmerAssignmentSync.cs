using GrainLedger.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

internal static class FarmerAssignmentSync
{
    // An accepted Farmer link gives access to the plot-seasons of that Farmer's own plots.
    // An existing assignment, including a revoked one, is left alone so revocation remains effective.
    internal static async Task AddForLinkAsync(AppDbContext db, FarmerAccessLink link, Guid actorId,
        DateTimeOffset now, CancellationToken ct)
    {
        var owned = await (from ps in db.PlotSeasons.AsNoTracking()
            join plot in db.Plots.AsNoTracking() on ps.PlotId equals plot.Id
            join season in db.CropSeasons.AsNoTracking() on ps.SeasonId equals season.Id
            where ps.CompanyId == link.CompanyId && plot.CompanyId == link.CompanyId &&
                season.CompanyId == link.CompanyId && plot.FarmerId == link.FarmerId &&
                !ps.IsDeleted && !plot.IsDeleted
            select new { ps.Id, season.StartsOn, season.EndsOn }).ToArrayAsync(ct);
        var existing = await db.Set<FarmerPlotSeasonAssignment>().AsNoTracking()
            .Where(x => x.AccessLinkId == link.Id && x.CompanyId == link.CompanyId)
            .Select(x => x.PlotSeasonId).ToArrayAsync(ct);
        var assigned = existing.ToHashSet();
        foreach (var source in owned.Where(x => !assigned.Contains(x.Id)))
            db.Add(New(link, source.Id, source.StartsOn, source.EndsOn, actorId, now));
    }

    internal static async Task AddForPlotSeasonAsync(AppDbContext db, PlotSeason plotSeason, Guid farmerId,
        CropSeason season, Guid actorId, DateTimeOffset now, CancellationToken ct)
    {
        var links = await db.Set<FarmerAccessLink>().AsNoTracking()
            .Where(x => x.CompanyId == plotSeason.CompanyId && x.FarmerId == farmerId && x.Status == "ACTIVE")
            .ToArrayAsync(ct);
        foreach (var link in links)
            db.Add(New(link, plotSeason.Id, season.StartsOn, season.EndsOn, actorId, now));
    }

    private static FarmerPlotSeasonAssignment New(FarmerAccessLink link, Guid plotSeasonId,
        DateOnly startsOn, DateOnly endsOn, Guid actorId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(), CompanyId = link.CompanyId, AccessLinkId = link.Id,
        PlotSeasonId = plotSeasonId, StartsOn = startsOn, EndsOn = endsOn,
        AssignedBy = actorId, AssignedAt = now
    };
}
