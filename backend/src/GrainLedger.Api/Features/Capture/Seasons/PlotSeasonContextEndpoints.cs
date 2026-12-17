using System.Globalization;
using System.Security.Claims;
using GrainLedger.Api.Features.Catalogs;
using GrainLedger.Api.Features.Identity;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

public sealed record SprayAdvisoryPreviewRequest(IReadOnlyList<Guid>? SubstanceIds);
public sealed record CaptureMarketReference(Guid Id, string Code, string Name);
public sealed record CaptureMarketOptions(IReadOnlyList<CaptureMarketReference> Items);
public sealed record SprayAdvisoryMrlVersion(Guid Id, int VersionNo, DateTimeOffset? EffectiveFrom,
    DateTimeOffset? EffectiveTo, string? SourceRef);
public sealed record SprayAdvisoryItem(Guid SubstanceId, string? LimitValue, string? Unit, string Status);
public sealed record SprayAdvisoryResponse(Guid PlotSeasonId, CaptureMarketReference? TargetMarket,
    string? CommitmentNote, string AdvisoryKind, DateTimeOffset EvaluatedAt,
    CaptureMarketReference? Commodity, string Status, SprayAdvisoryMrlVersion? MrlVersion,
    IReadOnlyList<SprayAdvisoryItem> Items);

public static class PlotSeasonContextEndpoints
{
    public static IEndpointRouteBuilder MapPlotSeasonContextEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/plot-seasons").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>();
        group.MapGet("/market-options", MarketsAsync);
        group.MapPost("/{id:guid}/spray-advisory-preview", AdvisoryAsync);
        return endpoints;
    }

    private static async Task<IResult> MarketsAsync(ClaimsPrincipal principal, ICurrentAccess access,
        AppDbContext db, CancellationToken ct)
    {
        if (!await CanReadAsync(principal, access, db, ct)) return Results.Forbid();
        var rows = await db.Markets.AsNoTracking().OrderBy(x => x.Code).ThenBy(x => x.Id)
            .Select(x => new CaptureMarketReference(x.Id, x.Code, x.Name)).ToArrayAsync(ct);
        return Results.Ok(new CaptureMarketOptions(rows));
    }

    private static async Task<IResult> AdvisoryAsync(Guid id, SprayAdvisoryPreviewRequest request,
        ClaimsPrincipal principal, ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        if (!await CanReadAsync(principal, access, db, ct)) return Results.Forbid();
        var companyId = await CaptureActor.GetCustomerCompanyAsync(principal, db, ct);
        var plotSeason = await db.PlotSeasons.AsNoTracking()
            .Where(x => x.CompanyId == companyId && x.Id == id)
            .Select(x => new { x.TargetMarketId, x.CommitmentNote }).SingleOrDefaultAsync(ct);
        if (plotSeason is null) return Results.Problem(statusCode: 404, title: "Plot-season not found.",
            extensions: new Dictionary<string, object?> { ["code"] = "PLOT_SEASON_NOT_FOUND" });
        if (request.SubstanceIds is null || request.SubstanceIds.Count > 100 || request.SubstanceIds.Contains(Guid.Empty))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["substanceIds"] = ["Provide up to 100 valid substance IDs."] });
        var ids = request.SubstanceIds.Distinct().Order().ToArray();
        if (await db.ActiveSubstances.AsNoTracking().CountAsync(x => ids.Contains(x.Id), ct) != ids.Length)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["substanceIds"] = ["An active substance does not exist in the catalog."] });
        var market = await db.Markets.AsNoTracking().Where(x => x.Id == plotSeason.TargetMarketId)
            .Select(x => new CaptureMarketReference(x.Id, x.Code, x.Name)).SingleOrDefaultAsync(ct);
        var instant = clock.GetUtcNow();
        SprayAdvisoryResponse Result(string status, CaptureMarketReference? commodity = null,
            ApplicableMrlResult? mrl = null) => new(id, market, plotSeason.CommitmentNote, "REFERENCE_ONLY", instant,
                commodity, status, mrl?.VersionId is { } versionId && mrl.VersionNo is { } versionNo
                    ? new(versionId, versionNo, mrl.EffectiveFrom, mrl.EffectiveTo, mrl.SourceRef) : null,
                ids.Select(substanceId =>
                {
                    var limit = mrl?.Limits.SingleOrDefault(x => x.SubstanceId == substanceId);
                    return new SprayAdvisoryItem(substanceId,
                        limit?.LimitValue.ToString("0.############################", CultureInfo.InvariantCulture),
                        limit?.Unit, limit is null ? "LIMIT_NOT_AVAILABLE" : "AVAILABLE");
                }).ToArray());
        if (market is null) return Results.Ok(Result("NO_TARGET_MARKET"));
        // Farm context is paddy. A RICE table must never silently stand in for PADDY.
        var commodity = await db.Commodities.AsNoTracking().Where(x => x.Code == "PADDY")
            .Select(x => new CaptureMarketReference(x.Id, x.Code, x.Name)).SingleOrDefaultAsync(ct);
        if (commodity is null) return Results.Ok(Result("COMMODITY_NOT_AVAILABLE"));
        var applicable = await new ApplicableMrlRead(db).ResolveAsync(market.Id, commodity.Id, instant, ct);
        return Results.Ok(Result(applicable.Status switch
        {
            "FOUND" => "AVAILABLE", "AMBIGUOUS" => "MRL_AMBIGUOUS", _ => "MRL_NOT_AVAILABLE"
        }, commodity, applicable));
    }

    private static async Task<bool> CanReadAsync(ClaimsPrincipal principal, ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        if (!await access.HasPermissionAsync("farms.read", ct) && !await access.HasPermissionAsync("farms.write", ct)) return false;
        var company = await CaptureActor.GetCustomerCompanyAsync(principal, db, ct);
        return company is not null && await access.CanAccessOrganizationAsync(company.Value, ct);
    }
}
