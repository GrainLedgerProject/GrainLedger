using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using GrainLedger.Api.Features.Catalogs;
using GrainLedger.Api.Features.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GrainLedger.Api.Features.Capture;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SprayIngredientInput(Guid SubstanceId, string? LabelConcentration = null, string? LabelConcentrationUnit = null);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SprayItemInput(string? ProductName, Guid? SubstanceId,
    string? AppliedAmount = null, string? AppliedUnit = null,
    string? LabelConcentration = null, string? LabelConcentrationUnit = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SprayIngredientInput>? Ingredients = null);
public sealed record SprayDeclarationInput(Guid EntityId, Guid PlotSeasonId, DateOnly AppliedOn,
    string? InformationSource, string? EvidenceRef, IReadOnlyList<SprayItemInput?>? Items,
    string? TreatedAreaHa = null);
public sealed record RecordSprayDeclarationRequest(string? DeviceId, Guid ClientOperationId,
    DateTimeOffset CapturedAt, int PayloadSchemaVersion, SprayDeclarationInput? Payload);
public sealed record SprayItemResponse(Guid Id, string? ProductName, Guid? SubstanceId,
    string? AppliedAmount = null, string? AppliedUnit = null,
    string? LabelConcentration = null, string? LabelConcentrationUnit = null,
    IReadOnlyList<SprayIngredientInput>? Ingredients = null);
public sealed record SprayDeclarationResponse(Guid Id, Guid PlotSeasonId, DateOnly AppliedOn,
    string InformationSource, string? EvidenceRef, DateTimeOffset CapturedAt, DateTimeOffset RecordedAt,
    Guid RecordedBy, IReadOnlyList<SprayItemResponse> Items, string? TreatedAreaHa = null,
    Guid? SupersedesDeclarationId = null);
public sealed record SprayDeclarationSummary(Guid Id, Guid PlotSeasonId, DateOnly AppliedOn,
    DateTimeOffset RecordedAt, Guid RecordedBy, string? EvidenceRef, int ItemCount,
    string? PlotCode = null, string? SeasonName = null);
public sealed record SprayDeclarationListResponse(IReadOnlyList<SprayDeclarationSummary> Items,
    int Page, int PageSize, bool HasMore);

public static class SprayDeclarationEndpoints
{
    private const string EventType = "SPRAY_DECLARATION_RECORDED";

    public static IEndpointRouteBuilder MapSprayDeclarationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/spray-declarations").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Spray declarations");
        group.MapPost("", RecordAsync).RequireAuthorization("farms.write");
        group.MapGet("", ListAsync);
        group.MapGet("/{id:guid}", GetAsync);
        return endpoints;
    }

    private static async Task<IResult> RecordAsync(RecordSprayDeclarationRequest request, ClaimsPrincipal principal,
        ICurrentAccess access, AppDbContext db,
        TimeProvider clock, CancellationToken ct)
    {
        var companyId = await CaptureActor.GetCustomerCompanyAsync(access, ct);
        if (companyId is null || !await access.CanAccessOrganizationAsync(companyId.Value, ct)) return Results.Forbid();
        var errors = Validate(request);
        if (errors.Count > 0) return Results.ValidationProblem(errors);

        var payload = request.Payload!;
        var actorId = Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var deviceId = request.DeviceId!.Trim();
        var capturedAt = request.CapturedAt.ToUniversalTime();
        var appliedOn = payload.AppliedOn;
        var informationSource = payload.InformationSource!.Trim();
        var evidenceRef = Clean(payload.EvidenceRef);
        var treatedAreaHa = NormalizeDecimal(payload.TreatedAreaHa);
        var inputs = payload.Items!.Select(x => new SprayItemInput(Clean(x!.ProductName), x.SubstanceId,
            NormalizeDecimal(x.AppliedAmount), Clean(x.AppliedUnit)?.ToUpperInvariant(),
            NormalizeDecimal(x.LabelConcentration), Clean(x.LabelConcentrationUnit)?.ToUpperInvariant(),
            x.Ingredients?.Select(i => new SprayIngredientInput(i.SubstanceId,
                NormalizeDecimal(i.LabelConcentration), Clean(i.LabelConcentrationUnit)?.ToUpperInvariant())).ToArray())).ToArray();
        var legacyShape = treatedAreaHa is null && inputs.All(x => x.AppliedAmount is null &&
            x.AppliedUnit is null && x.LabelConcentration is null && x.LabelConcentrationUnit is null && x.Ingredients is null);
        var canonical = legacyShape
            ? JsonSerializer.Serialize(new { operationType = EventType, request.PayloadSchemaVersion,
                capturedAt, payload.EntityId, payload.PlotSeasonId, appliedOn, informationSource, evidenceRef,
                items = inputs.Select(x => new { x.ProductName, x.SubstanceId }).ToArray() })
            : inputs.All(x => x.Ingredients is null)
            ? JsonSerializer.Serialize(new { operationType = EventType, request.PayloadSchemaVersion,
                capturedAt, payload.EntityId, payload.PlotSeasonId, appliedOn, informationSource, evidenceRef,
                treatedAreaHa, items = inputs.Select(x => new { x.ProductName, x.SubstanceId, x.AppliedAmount,
                    x.AppliedUnit, x.LabelConcentration, x.LabelConcentrationUnit }).ToArray() })
            : JsonSerializer.Serialize(new { operationType = EventType, request.PayloadSchemaVersion,
                capturedAt, payload.EntityId, payload.PlotSeasonId, appliedOn, informationSource, evidenceRef,
                treatedAreaHa, items = inputs });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var lockKey = $"{companyId.Value:N}:{deviceId}:{request.ClientOperationId:N}";

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        if (!await CropSeasonEndpoints.HasPermissionInTransactionAsync(db, actorId,
                "farms.write", companyId.Value, ct: ct))
            return Results.Forbid();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", ct);
        var prior = await db.OfflineOperations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.CompanyId == companyId.Value && x.DeviceId == deviceId && x.ClientOperationId == request.ClientOperationId, ct);
        if (prior is not null)
        {
            if (prior.PayloadHash != hash)
                return Problem(409, "OPERATION_CONFLICT", "The operation ID has already been used with different content.");
            if (prior.Status == "APPLIED" && prior.ResultPayload is not null)
                return Results.Ok(JsonSerializer.Deserialize<SprayDeclarationResponse>(prior.ResultPayload));
            return Problem(409, "OPERATION_NOT_APPLIED", "This operation has no accepted result.");
        }

        if (!await db.PlotSeasons.AsNoTracking().AnyAsync(x =>
                x.CompanyId == companyId.Value && x.Id == payload.PlotSeasonId, ct))
            return Problem(409, "SOURCE_RECORD_NOT_READY", "The plot-season is not available.");
        if (await db.SprayDeclarations.AsNoTracking().AnyAsync(x => x.Id == payload.EntityId, ct))
            return Problem(409, "ENTITY_ALREADY_EXISTS", "The spray declaration ID already exists.");

        var substanceIds = inputs.SelectMany(x => x.Ingredients is null
            ? x.SubstanceId.HasValue ? [x.SubstanceId.Value] : Array.Empty<Guid>()
            : x.Ingredients.Select(i => i.SubstanceId)).Distinct().ToArray();
        var knownSubstances = await db.Database
            .SqlQuery<Guid>($"SELECT id AS \"Value\" FROM grainledger.catalog_active_substances WHERE id=ANY({substanceIds})")
            .ToListAsync(ct);
        if (knownSubstances.Count != substanceIds.Length)
            return Results.ValidationProblem(new Dictionary<string, string[]> {
                ["payload.items"] = ["An active substance does not exist in the catalog."] });
        var now = clock.GetUtcNow();
        var header = new SprayDeclaration { Id = payload.EntityId, CompanyId = companyId.Value,
            PlotSeasonId = payload.PlotSeasonId, AppliedOn = appliedOn, RecordedBy = actorId,
            RecordedAt = now, EvidenceRef = evidenceRef,
            TreatedAreaHa = treatedAreaHa is null ? null : decimal.Parse(treatedAreaHa, CultureInfo.InvariantCulture) };
        var items = inputs.Select(x => new SprayItem { Id = Guid.NewGuid(), CompanyId = companyId.Value,
            DeclarationId = header.Id, ProductName = x.ProductName, SubstanceId = x.SubstanceId,
            AppliedAmount = x.AppliedAmount is null ? null : decimal.Parse(x.AppliedAmount, CultureInfo.InvariantCulture),
            AppliedUnit = x.AppliedUnit,
            LabelConcentration = x.LabelConcentration is null ? null : decimal.Parse(x.LabelConcentration, CultureInfo.InvariantCulture),
            LabelConcentrationUnit = x.LabelConcentrationUnit }).ToArray();
        var ingredients = inputs.Zip(items).SelectMany(pair => pair.First.Ingredients?.Select(i => new SprayItemIngredient {
            Id = Guid.NewGuid(), CompanyId = companyId.Value, SprayItemId = pair.Second.Id, SubstanceId = i.SubstanceId,
            LabelConcentration = i.LabelConcentration is null ? null : decimal.Parse(i.LabelConcentration, CultureInfo.InvariantCulture),
            LabelConcentrationUnit = i.LabelConcentrationUnit }) ?? []).ToArray();
        var itemResponses = items.OrderBy(x => x.Id).Select(x => new SprayItemResponse(x.Id, x.ProductName, x.SubstanceId,
            FormatDecimal(x.AppliedAmount), x.AppliedUnit,
            FormatDecimal(x.LabelConcentration), x.LabelConcentrationUnit,
            ingredients.Where(i => i.SprayItemId == x.Id).Select(i => new SprayIngredientInput(i.SubstanceId,
                FormatDecimal(i.LabelConcentration), i.LabelConcentrationUnit)).ToArray())).ToArray();
        var result = new SprayDeclarationResponse(header.Id, header.PlotSeasonId, header.AppliedOn,
            informationSource, header.EvidenceRef, capturedAt, now, actorId, itemResponses, treatedAreaHa);
        var businessEvent = new CaptureBusinessEvent { CompanyId = companyId, ActorId = actorId,
            EventType = EventType, OccurredAt = capturedAt, RecordedAt = now,
            CorrelationId = request.ClientOperationId,
            Payload = JsonSerializer.Serialize(new { schemaVersion = 2, sprayDeclarationId = header.Id,
                header.PlotSeasonId, appliedOn, informationSource, evidenceRef, treatedAreaHa,
                items = itemResponses }) };
        db.SprayDeclarations.Add(header);
        db.SprayItems.AddRange(items);
        db.SprayItemIngredients.AddRange(ingredients);
        db.BusinessEvents.Add(businessEvent);
        db.OfflineOperations.Add(new CaptureOperation { CompanyId = companyId.Value, SubmittedBy = actorId,
            DeviceId = deviceId, ClientOperationId = request.ClientOperationId, PayloadHash = hash,
            Payload = canonical, CapturedAt = capturedAt, ReceivedAt = now, Status = "APPLIED",
            AppliedEventId = businessEvent.Id, ResultPayload = JsonSerializer.Serialize(result) });
        try
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg)
        {
            if (pg.ConstraintName == "capture_PK_spray_declarations")
                return Problem(409, "ENTITY_ALREADY_EXISTS", "The spray declaration ID already exists.");
            if (pg.ConstraintName == "capture_ux_offline_operations_company_device_operation")
                return Problem(409, "OPERATION_CONFLICT", "The operation ID was used concurrently. Retry the original request.");
            throw;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation } pg)
        {
            if (pg.ConstraintName == "capture_fk_spray_declarations_company_plot_season")
                return Problem(409, "SOURCE_RECORD_NOT_READY", "The plot-season is not available.");
            if (pg.ConstraintName == "capture_fk_spray_items_substance")
                return Problem(409, "CATALOG_REFERENCE_CHANGED", "An active substance changed. Read the catalog again.");
            throw;
        }
        return Results.Created($"/api/spray-declarations/{header.Id}", result);
    }

    private static async Task<IResult> ListAsync(HttpContext http, ClaimsPrincipal principal, ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        if (!await CanReadAsync(access, ct)) return Results.Forbid();
        var companyId = await CaptureActor.GetCustomerCompanyAsync(access, ct);
        if (companyId is null || !await access.CanAccessOrganizationAsync(companyId.Value, ct)) return Results.Forbid();
        if (!TryQuery(http, out var plotSeasonId, out var page, out var pageSize))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["query"] = ["Invalid filter or pagination value."] });
        var query = CurrentSprayDeclarations.Query(db).AsNoTracking().Where(x => x.CompanyId == companyId.Value);
        if (plotSeasonId is { } id) query = query.Where(x => x.PlotSeasonId == id);
        var rows = await (from declaration in query.OrderByDescending(x => x.AppliedOn).ThenBy(x => x.Id)
            join plotSeason in db.PlotSeasons.AsNoTracking() on new { declaration.CompanyId, Id = declaration.PlotSeasonId } equals new { plotSeason.CompanyId, plotSeason.Id }
            join plot in db.Plots.AsNoTracking() on new { plotSeason.CompanyId, Id = plotSeason.PlotId } equals new { plot.CompanyId, plot.Id }
            join season in db.CropSeasons.AsNoTracking() on new { plotSeason.CompanyId, Id = plotSeason.SeasonId } equals new { season.CompanyId, season.Id }
            select new SprayDeclarationSummary(declaration.Id, declaration.PlotSeasonId, declaration.AppliedOn,
                declaration.RecordedAt, declaration.RecordedBy, declaration.EvidenceRef,
                db.SprayItems.Count(item => item.CompanyId == companyId.Value && item.DeclarationId == declaration.Id),
                plot.Code, season.Name))
            .Skip((page - 1) * pageSize).Take(pageSize + 1).ToListAsync(ct);
        return Results.Ok(new SprayDeclarationListResponse(rows.Take(pageSize).ToArray(),
            page, pageSize, rows.Count > pageSize));
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal principal, ICurrentAccess access, AppDbContext db, CancellationToken ct)
    {
        if (!await CanReadAsync(access, ct)) return Results.Forbid();
        var companyId = await CaptureActor.GetCustomerCompanyAsync(access, ct);
        if (companyId is null || !await access.CanAccessOrganizationAsync(companyId.Value, ct)) return Results.Forbid();
        var header = await db.SprayDeclarations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.CompanyId == companyId.Value && x.Id == id, ct);
        if (header is null) return Problem(404, "SPRAY_DECLARATION_NOT_FOUND", "Spray declaration not found.");
        var eventFilter = JsonSerializer.Serialize(new { sprayDeclarationId = id });
        var businessEvent = await db.BusinessEvents.AsNoTracking().SingleOrDefaultAsync(x =>
            x.CompanyId == companyId.Value && x.EventType == EventType &&
            EF.Functions.JsonContains(x.Payload, eventFilter), ct);
        if (businessEvent is null)
            return Problem(500, "SPRAY_EVENT_MISSING", "The declaration history is incomplete.");
        using var eventPayload = JsonDocument.Parse(businessEvent.Payload);
        if (!eventPayload.RootElement.TryGetProperty("informationSource", out var source) ||
            source.ValueKind != JsonValueKind.String)
            return Problem(500, "SPRAY_EVENT_INVALID", "The declaration history is incomplete.");
        var storedItems = await db.SprayItems.AsNoTracking().Where(x =>
            x.CompanyId == companyId.Value && x.DeclarationId == header.Id)
            .OrderBy(x => x.Id).ToListAsync(ct);
        var itemIds = storedItems.Select(x => x.Id).ToArray();
        var storedIngredients = await db.SprayItemIngredients.AsNoTracking().Where(x => x.CompanyId == companyId.Value &&
            itemIds.Contains(x.SprayItemId)).OrderBy(x => x.Id).ToListAsync(ct);
        var items = storedItems.Select(x => new SprayItemResponse(x.Id, x.ProductName,
                x.SubstanceId, FormatDecimal(x.AppliedAmount), x.AppliedUnit,
                FormatDecimal(x.LabelConcentration), x.LabelConcentrationUnit,
                storedIngredients.Where(i => i.SprayItemId == x.Id).Select(i => new SprayIngredientInput(i.SubstanceId,
                    FormatDecimal(i.LabelConcentration), i.LabelConcentrationUnit)).ToArray())).ToArray();
        return Results.Ok(new SprayDeclarationResponse(header.Id, header.PlotSeasonId, header.AppliedOn,
            source.GetString()!, header.EvidenceRef, businessEvent.OccurredAt, header.RecordedAt,
            header.RecordedBy, items, FormatDecimal(header.TreatedAreaHa), header.SupersedesDeclarationId));
    }

    private static Dictionary<string, string[]> Validate(RecordSprayDeclarationRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.DeviceId) || request.DeviceId.Trim().Length > 100)
            errors["deviceId"] = ["Device ID is required and must not exceed 100 characters."];
        if (request.ClientOperationId == Guid.Empty) errors["clientOperationId"] = ["Operation ID is required."];
        if (request.CapturedAt == default) errors["capturedAt"] = ["Capture time is required."];
        if (request.PayloadSchemaVersion != 2) errors["payloadSchemaVersion"] = ["Unsupported payload version. Use 2 for spray declarations."];
        if (request.Payload is null) { errors["payload"] = ["Spray data is required."]; return errors; }
        var payload = request.Payload;
        if (payload.EntityId == Guid.Empty) errors["payload.entityId"] = ["Declaration ID is required."];
        if (payload.PlotSeasonId == Guid.Empty) errors["payload.plotSeasonId"] = ["Plot-season ID is required."];
        if (payload.AppliedOn == default || (request.CapturedAt != default &&
            payload.AppliedOn > DateOnly.FromDateTime(request.CapturedAt.ToOffset(TimeSpan.FromHours(7)).DateTime)))
            errors["payload.appliedOn"] = ["Application date must exist and must not be after the capture date (Vietnam time)."];
        if (string.IsNullOrWhiteSpace(payload.InformationSource))
            errors["payload.informationSource"] = ["Information source is required."];
        if (payload.TreatedAreaHa is not null && !ValidPositiveDecimal(payload.TreatedAreaHa, 4, 99999999m))
            errors["payload.treatedAreaHa"] = ["Treated area must be a positive number of hectares with at most 4 decimal places."];
        if (payload.Items is null || payload.Items.Count == 0)
        {
            errors["payload.items"] = ["At least one spray item is required."];
            return errors;
        }
        for (var i = 0; i < payload.Items.Count; i++)
        {
            var item = payload.Items[i];
            if (item is null) { errors[$"payload.items[{i}]"] = ["Spray item is required."]; continue; }
            if (Clean(item.ProductName) is null && item.SubstanceId is null)
                errors[$"payload.items[{i}].productName"] = ["Provide a product name or an active substance."];
            if (item.Ingredients is not null)
            {
                if (Clean(item.ProductName) is null || item.SubstanceId is not null || item.LabelConcentration is not null ||
                    item.LabelConcentrationUnit is not null || item.Ingredients.Count is < 1 or > 20 ||
                    item.Ingredients.Any(x => x is null || x.SubstanceId == Guid.Empty) ||
                    item.Ingredients.Select(x => x.SubstanceId).Distinct().Count() != item.Ingredients.Count)
                    errors[$"payload.items[{i}].ingredients"] = ["A product with multiple ingredients needs a name, 1 to 20 distinct substances, and no legacy substance fields."];
                else
                {
                    foreach (var ingredient in item.Ingredients)
                    {
                        if (!ValidPair(ingredient.LabelConcentration, ingredient.LabelConcentrationUnit, 12, 999999999999m,
                            ["G/L", "G/KG", "MG/L", "MG/KG", "%"]) ||
                            Clean(ingredient.LabelConcentrationUnit) == "%" &&
                            decimal.TryParse(ingredient.LabelConcentration, NumberStyles.AllowDecimalPoint,
                                CultureInfo.InvariantCulture, out var ingredientPercentage) && ingredientPercentage > 100)
                            errors[$"payload.items[{i}].ingredients"] = ["Each ingredient needs a valid label concentration and unit when supplied."];
                    }
                }
            }
            if (item.SubstanceId == Guid.Empty)
                errors[$"payload.items[{i}].substanceId"] = ["Active substance ID must not be empty."];
            if (!ValidPair(item.AppliedAmount, item.AppliedUnit, 12, 999999999999m, ["L", "ML", "KG", "G"]))
                errors[$"payload.items[{i}].appliedAmount"] = ["Provide a positive amount and unit (L, ML, KG or G) together."];
            if (item.AppliedAmount is not null && payload.TreatedAreaHa is null)
                errors["payload.treatedAreaHa"] = ["Treated area is required when an applied amount is provided."];
            if (!ValidPair(item.LabelConcentration, item.LabelConcentrationUnit, 12, 999999999999m,
                ["G/L", "G/KG", "MG/L", "MG/KG", "%"]))
                errors[$"payload.items[{i}].labelConcentration"] = ["Provide a positive label concentration and unit (G/L, G/KG, MG/L, MG/KG or %) together."];
            if (Clean(item.LabelConcentrationUnit) == "%" &&
                decimal.TryParse(item.LabelConcentration, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var percentage) && percentage > 100)
                errors[$"payload.items[{i}].labelConcentration"] = ["Label concentration percentage cannot exceed 100."];
            if (item.LabelConcentration is not null && item.SubstanceId is null)
                errors[$"payload.items[{i}].substanceId"] = ["Identify the active substance for this label concentration."];
        }
        return errors;
    }

    private static bool TryQuery(HttpContext http, out Guid? plotSeasonId, out int page, out int pageSize)
    {
        plotSeasonId = null; page = 1; pageSize = 20;
        var query = http.Request.Query;
        if (query.TryGetValue("plotSeasonId", out var plotValues))
        {
            if (plotValues.Count != 1 || !Guid.TryParse(plotValues[0], out var parsed) || parsed == Guid.Empty)
                return false;
            plotSeasonId = parsed;
        }
        if (query.TryGetValue("page", out var pageValues) &&
            (pageValues.Count != 1 || !int.TryParse(pageValues[0], NumberStyles.None,
                CultureInfo.InvariantCulture, out page) || page < 1)) return false;
        if (query.TryGetValue("pageSize", out var sizeValues) &&
            (sizeValues.Count != 1 || !int.TryParse(sizeValues[0], NumberStyles.None,
                CultureInfo.InvariantCulture, out pageSize) || pageSize is < 1 or > 100)) return false;
        return page - 1 <= int.MaxValue / pageSize;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static string? FormatDecimal(decimal? value) => value?.ToString("0.############################", CultureInfo.InvariantCulture);
    private static string? NormalizeDecimal(string? value) => ValidPositiveDecimal(value, 12, 999999999999m)
        ? decimal.Parse(value!, CultureInfo.InvariantCulture).ToString("0.############################", CultureInfo.InvariantCulture) : null;
    private static bool ValidPositiveDecimal(string? value, int scale, decimal maximum) =>
        value is not null && decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) &&
        number > 0 && number <= maximum && decimal.Round(number, scale) == number;
    private static bool ValidPair(string? value, string? unit, int scale, decimal maximum, string[] units) =>
        value is null && string.IsNullOrWhiteSpace(unit) ||
        ValidPositiveDecimal(value, scale, maximum) && units.Contains(Clean(unit)?.ToUpperInvariant());
    private static async Task<bool> CanReadAsync(ICurrentAccess access, CancellationToken ct) =>
        await access.HasPermissionAsync("farms.read", ct) || await access.HasPermissionAsync("farms.write", ct);
    private static IResult Problem(int status, string code, string title) =>
        Results.Problem(statusCode: status, title: title,
            extensions: new Dictionary<string, object?> { ["code"] = code });
}
