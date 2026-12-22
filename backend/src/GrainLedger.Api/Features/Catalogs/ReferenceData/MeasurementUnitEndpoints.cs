using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using GrainLedger.Api.Features.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GrainLedger.Api.Features.Catalogs;

public sealed record CreateMeasurementUnitRequest(string? Code, string? Name, string? QuantityKind);
public sealed record UpdateMeasurementUnitRequest(string? Name, string? Code, string? QuantityKind);
public sealed record MeasurementUnitResponse(Guid Id, string Code, string Name, string QuantityKind, Guid? CreatedBy, uint Version, bool CanEdit, bool CanDelete, bool IsDeleted);
public sealed record MeasurementUnitListResponse(IReadOnlyList<MeasurementUnitResponse> Items, int Page, int PageSize, int TotalCount, bool HasMore);

public static class MeasurementUnitEndpoints
{
    public static IEndpointRouteBuilder MapMeasurementUnitEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/measurement-units").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Measurement units");
        group.MapPost("", CreateAsync).RequireAuthorization("platform.configure");
        group.MapGet("", ListAsync);
        group.MapGet("/{id:guid}", GetAsync);
        group.MapPatch("/{id:guid}", UpdateAsync).RequireAuthorization("platform.configure");
        group.MapDelete("/{id:guid}", DeleteAsync).RequireAuthorization("platform.configure");
        return endpoints;
    }

    private static async Task<IResult> CreateAsync(CreateMeasurementUnitRequest request, HttpContext http, ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var actorId = await GetActiveActorAsync(access, ct);
        if (actorId is null) return Results.Forbid();
        var code = request.Code?.Trim().ToUpperInvariant();
        var name = request.Name?.Trim();
        var quantityKind = request.QuantityKind?.Trim().ToUpperInvariant();
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(code) || code.Length > 30)
            errors["code"] = ["Code is required and must not exceed 30 characters."];
        if (string.IsNullOrWhiteSpace(name)) errors["name"] = ["Name is required."];
        if (!IsSupportedKind(quantityKind))
            errors["quantityKind"] = ["Use MASS, AREA, RESIDUE_CONCENTRATION, APPLICATION_RATE, or FRACTION."];
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var unit = new MeasurementUnit { Id = Guid.NewGuid(), Code = code!, Name = name!, QuantityKind = quantityKind!, CreatedBy = actorId.Value };
        if (await db.MeasurementUnits.AnyAsync(x => x.Code == unit.Code, ct))
            return Problem(409, "MEASUREMENT_UNIT_CODE_EXISTS", "Measurement unit code already exists.");
        db.MeasurementUnits.Add(unit);
        db.CatalogEvents.Add(new CatalogEvent
        {
            ActorId = actorId.Value, EventType = "MEASUREMENT_UNIT_CREATED", ResourceType = "MEASUREMENT_UNIT",
            ResourceId = unit.Id, OccurredAt = clock.GetUtcNow(), CorrelationId = Guid.NewGuid(),
            AfterState = State(unit)
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problem(409, "MEASUREMENT_UNIT_CODE_EXISTS", "Measurement unit code already exists.");
        }
        SetEtag(http, unit.Version);
        return Results.Created($"/api/measurement-units/{unit.Id}", ToResponse(unit, actorId.Value, true));
    }

    private static async Task<IResult> ListAsync(string? q, string? page, string? pageSize, string? sortBy, string? sortDirection,
        ClaimsPrincipal principal, ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var actorId = await GetActiveActorAsync(access, ct);
        if (actorId is null) return Results.Forbid();
        if (!TryPage(page, pageSize, out var currentPage, out var size) || q?.Length > 100 ||
            sortBy is not (null or "code" or "name") || sortDirection is not (null or "asc" or "desc"))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["query"] = ["Invalid search, sort, or pagination value."] });
        var canConfigure = await access.HasPermissionAsync("platform.configure", ct);
        var query = db.MeasurementUnits.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(x => EF.Functions.ILike(x.Code, pattern, "\\") || EF.Functions.ILike(x.Name, pattern, "\\"));
        }
        var totalCount = await query.CountAsync(ct);
        var descending = sortDirection == "desc";
        var rows = sortBy == "name"
            ? descending
                ? await query.OrderByDescending(x => x.Name).ThenBy(x => x.Id).Skip((currentPage - 1) * size).Take(size).ToListAsync(ct)
                : await query.OrderBy(x => x.Name).ThenBy(x => x.Id).Skip((currentPage - 1) * size).Take(size).ToListAsync(ct)
            : descending
                ? await query.OrderByDescending(x => x.Code).ThenBy(x => x.Id).Skip((currentPage - 1) * size).Take(size).ToListAsync(ct)
                : await query.OrderBy(x => x.Code).ThenBy(x => x.Id).Skip((currentPage - 1) * size).Take(size).ToListAsync(ct);
        return Results.Ok(new MeasurementUnitListResponse(rows.Select(x => ToResponse(x, actorId.Value, canConfigure)).ToList(),
            currentPage, size, totalCount, currentPage * (long)size < totalCount));
    }

    private static async Task<IResult> GetAsync(Guid id, HttpContext http, ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        var actorId = await GetActiveActorAsync(access, ct);
        if (actorId is null) return Results.Forbid();
        var unit = await db.MeasurementUnits.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (unit is null) return Problem(404, "MEASUREMENT_UNIT_NOT_FOUND", "Measurement unit not found.");
        SetEtag(http, unit.Version);
        return Results.Ok(ToResponse(unit, actorId.Value, await access.HasPermissionAsync("platform.configure", ct)));
    }

    private static async Task<IResult> UpdateAsync(Guid id, UpdateMeasurementUnitRequest request, HttpContext http, ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var actorId = await GetActiveActorAsync(access, ct);
        if (actorId is null) return Results.Forbid();
        var immutableErrors = new Dictionary<string, string[]>();
        if (request.Code is not null) immutableErrors["code"] = ["Code cannot be changed after creation."];
        if (request.QuantityKind is not null) immutableErrors["quantityKind"] = ["Quantity kind cannot be changed after creation; create a new measurement unit."];
        if (immutableErrors.Count > 0) return Results.ValidationProblem(immutableErrors);
        if (string.IsNullOrWhiteSpace(request.Name))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["name"] = ["Name is required."] });
        if (!http.Request.Headers.ContainsKey("If-Match"))
            return Problem(428, "IF_MATCH_REQUIRED", "Send the ETag from GET in the If-Match header.");
        var unit = await db.MeasurementUnits.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (unit is null) return Problem(404, "MEASUREMENT_UNIT_NOT_FOUND", "Measurement unit not found.");
        if (http.Request.Headers.IfMatch.ToString() != Etag(unit.Version))
            return Problem(412, "CATALOG_VERSION_STALE", "The catalog entry has changed. Read it again before editing.");
        if (unit.CreatedBy != actorId) return Results.Forbid();

        var name = request.Name.Trim();
        if (name == unit.Name)
        {
            SetEtag(http, unit.Version);
            return Results.Ok(ToResponse(unit, actorId.Value, true));
        }
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        if (await IsUnitInUseAsync(db, unit.Code, ct))
            return Problem(409, "MEASUREMENT_UNIT_IN_USE", "Measurement unit is referenced by procurement, spray, or MRL history and cannot be changed.");
        var before = State(unit);
        unit.Name = name;
        db.CatalogEvents.Add(new CatalogEvent
        {
            ActorId = actorId.Value, EventType = "MEASUREMENT_UNIT_UPDATED", ResourceType = "MEASUREMENT_UNIT",
            ResourceId = unit.Id, OccurredAt = clock.GetUtcNow(), CorrelationId = Guid.NewGuid(),
            BeforeState = before, AfterState = State(unit)
        });
        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Problem(412, "CATALOG_VERSION_STALE", "The catalog entry has changed. Read it again before editing.");
        }
        SetEtag(http, unit.Version);
        return Results.Ok(ToResponse(unit, actorId.Value, true));
    }

    private static async Task<IResult> DeleteAsync(Guid id, HttpContext http,
        ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var actorId = await GetActiveActorAsync(access, ct);
        if (actorId is null) return Results.Forbid();
        if (!http.Request.Headers.ContainsKey("If-Match"))
            return Problem(428, "IF_MATCH_REQUIRED", "Send the ETag from GET in the If-Match header.");
        var unit = await db.MeasurementUnits.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (unit is null) return Problem(404, "MEASUREMENT_UNIT_NOT_FOUND", "Measurement unit not found.");
        if (http.Request.Headers.IfMatch.ToString() != Etag(unit.Version))
            return Problem(412, "CATALOG_VERSION_STALE", "The catalog entry has changed. Read it again before editing.");
        if (unit.CreatedBy != actorId) return Results.Forbid();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        if (await IsUnitInUseAsync(db, unit.Code, ct))
            return Problem(409, "MEASUREMENT_UNIT_IN_USE", "Measurement unit is referenced by procurement, spray, or MRL history and cannot be deleted.");
        unit.IsDeleted = true;
        db.CatalogEvents.Add(new CatalogEvent { ActorId = actorId.Value, EventType = "MEASUREMENT_UNIT_DELETED",
            ResourceType = "MEASUREMENT_UNIT", ResourceId = id, OccurredAt = clock.GetUtcNow(), CorrelationId = Guid.NewGuid(),
            BeforeState = State(unit), AfterState = JsonSerializer.Serialize(new { unit.Id, unit.Code, unit.Name, unit.QuantityKind, unit.IsDeleted }) });
        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Problem(412, "CATALOG_VERSION_STALE", "The catalog entry has changed. Read it again before editing.");
        }
        return Results.NoContent();
    }

    private static Task<bool> IsUnitInUseAsync(AppDbContext db, string code, CancellationToken ct) =>
        db.Database.SqlQuery<bool>($"SELECT EXISTS (SELECT 1 FROM grainledger.capture_procurement_items WHERE measured_unit = {code}) OR EXISTS (SELECT 1 FROM grainledger.ledger_arrival_measurements WHERE measured_unit = {code}) OR EXISTS (SELECT 1 FROM grainledger.capture_spray_items WHERE rate_unit = {code}) OR EXISTS (SELECT 1 FROM grainledger.catalog_mrl_limits WHERE upper(unit) = upper({code})) AS \"Value\"").SingleAsync(ct);



    private static async Task<Guid?> GetActiveActorAsync(ICurrentAccess access, CancellationToken ct)
    {
        var actor = await access.GetActiveActorAsync(ct);
        if (actor?.Role is null || !Roles.All.TryGetValue(actor.Role, out var role) ||
            actor.OrganizationKind != role.OrganizationKind) return null;
        return actor.Id;
    }

    private static bool TryPage(string? page, string? pageSize, out int currentPage, out int size)
    {
        currentPage = 1;
        size = 25;
        if (page is not null && (!int.TryParse(page, NumberStyles.None, CultureInfo.InvariantCulture, out currentPage) || currentPage < 1)) return false;
        if (pageSize is not null && (!int.TryParse(pageSize, NumberStyles.None, CultureInfo.InvariantCulture, out size) || size is < 1 or > 100)) return false;
        return currentPage - 1 <= int.MaxValue / size;
    }

    private static bool IsSupportedKind(string? kind) => kind is
        "MASS" or "AREA" or "RESIDUE_CONCENTRATION" or "APPLICATION_RATE" or "FRACTION";
    private static string State(MeasurementUnit unit) => JsonSerializer.Serialize(new { unit.Id, unit.Code, unit.Name, unit.QuantityKind });
    private static string Etag(uint version) => $"\"{version}\"";
    private static void SetEtag(HttpContext http, uint version) => http.Response.Headers.ETag = Etag(version);
    private static MeasurementUnitResponse ToResponse(MeasurementUnit x, Guid actorId, bool canConfigure) =>
        new(x.Id, x.Code, x.Name, x.QuantityKind, x.CreatedBy, x.Version,
            canConfigure && x.CreatedBy == actorId && !x.IsDeleted,
            canConfigure && x.CreatedBy == actorId && !x.IsDeleted, x.IsDeleted);
    private static IResult Problem(int status, string code, string title) => Results.Problem(statusCode: status, title: title,
        extensions: new Dictionary<string, object?> { ["code"] = code });
}
