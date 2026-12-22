using System.Security.Claims;
using System.Text.Json;
using GrainLedger.Api.Features.Identity;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;
using Microsoft.OpenApi;

namespace GrainLedger.Api.Features.Catalogs;

public static class ResiduePolicyPackEndpoints
{
    public static IEndpointRouteBuilder MapResiduePolicyPackEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var methods = endpoints.MapGroup("/api/residue-method-policies").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Analytical method policies");
        DocumentListFilters(methods.MapGet("", ListMethodPoliciesAsync), ("companyId", "uuid"), ("methodId", "uuid"));
        methods.MapGet("/{id:guid}", GetMethodPolicyAsync);
        methods.MapPost("", PublishMethodPolicyAsync).RequireAuthorization(Permissions.ResiduePolicyManage);

        var mass = endpoints.MapGroup("/api/residue-mass-defaults").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Mass-conservation defaults");
        DocumentListFilters(mass.MapGet("", ListMassDefaultsAsync), ("companyId", "uuid"), ("commodityId", "uuid"));
        mass.MapGet("/{id:guid}", GetMassDefaultAsync);
        mass.MapPost("", PublishMassDefaultAsync).RequireAuthorization(Permissions.ResiduePolicyManage);

        var factors = endpoints.MapGroup("/api/residue-substance-factors").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Substance processing factors");
        DocumentListFilters(factors.MapGet("", ListSubstanceFactorsAsync), ("companyId", "uuid"), ("commodityId", "uuid"), ("substanceId", "uuid"));
        factors.MapGet("/{id:guid}", GetSubstanceFactorAsync);
        factors.MapPost("", PublishSubstanceFactorAsync);

        var packs = endpoints.MapGroup("/api/residue-packs").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Commodity residue policy packs");
        DocumentListFilters(packs.MapGet("", ListPacksAsync), ("companyId", "uuid"), ("commodityId", "uuid"), ("code", null));
        packs.MapGet("/{id:guid}", GetPackAsync);
        packs.MapPost("", PublishPackAsync).RequireAuthorization(Permissions.ResiduePolicyManage);

        var adoptions = endpoints.MapGroup("/api/residue-pack-adoptions").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Company residue pack adoptions");
        DocumentListFilters(adoptions.MapGet("", ListAdoptionsAsync), ("companyId", "uuid"));
        adoptions.MapGet("/{id:guid}", GetAdoptionAsync);
        adoptions.MapPost("", PublishAdoptionAsync).RequireAuthorization(Permissions.ResidueCompanyPolicyManage);

        return endpoints;
    }

    internal static void DocumentListFilters(RouteHandlerBuilder endpoint, params (string Name, string? Format)[] filters)
    {
        endpoint.AddOpenApiOperationTransformer((operation, _, _) =>
        {
            operation.Parameters ??= [];
            foreach (var (name, format) in filters)
                operation.Parameters.Add(new OpenApiParameter
                {
                    Name = name,
                    In = ParameterLocation.Query,
                    Required = false,
                    Schema = new OpenApiSchema { Type = format == "boolean" ? JsonSchemaType.Boolean : JsonSchemaType.String, Format = format == "boolean" ? null : format }
                });
            return Task.CompletedTask;
        });
    }

    // -------------------------------------------------------------------------
    // Method Policies (Layer 2b)
    // -------------------------------------------------------------------------
    private static async Task<IResult> ListMethodPoliciesAsync(HttpContext http, NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var scope = await ResidueReview.ReadScopeAsync(http, connection, null, ct);
        if (!scope.Allowed) return Results.Forbid();
        Guid? methodId = null;
        if (http.Request.Query.TryGetValue("methodId", out var raw) && raw.Count == 1 && !string.IsNullOrWhiteSpace(raw[0]))
        {
            if (!Guid.TryParse(raw[0], out var parsed)) return Results.BadRequest();
            methodId = parsed;
        }
        var items = await ReadMethodPoliciesAsync(connection, null, methodId, ct);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> GetMethodPolicyAsync(Guid id, HttpContext http, NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var scope = await ResidueReview.ReadScopeAsync(http, connection, null, ct);
        if (!scope.Allowed) return Results.Forbid();
        var item = await ReadMethodPolicyByIdAsync(connection, null, id, ct);
        return item is null ? Results.NotFound() : Results.Ok(item);
    }

    private static async Task<IResult> PublishMethodPolicyAsync(ResidueMethodPolicyVersion request, HttpContext http,
        AppDbContext db, CancellationToken ct)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        var errors = ResidueReview.ValidateLightweight(request.Id, request.EffectiveFrom, request.EffectiveTo,
            request.EvidenceRef, request.Note);
        if (request.MethodId == Guid.Empty || string.IsNullOrWhiteSpace(request.MethodCode))
            errors["methodId"] = ["Active analytical method ID and code are required."];
        if (request.VersionNo < 1) errors["versionNo"] = ["Positive version number required."];
        if (request.NumericInterpretationKind is not (null or "NUMERIC_ABSOLUTE_UNCERTAINTY" or "NUMERIC_RELATIVE_UNCERTAINTY") ||
            request.NdThresholdKind is not (null or "REPORTING_THRESHOLD" or "LOD" or "LOQ") ||
            (request.NumericInterpretationKind is null && !request.BelowLimit && request.NdThresholdKind is null) ||
            (request.NumericInterpretationKind == "NUMERIC_RELATIVE_UNCERTAINTY"
                ? !ResidueReview.Number(request.RelativeUncertaintyPercent)
                : request.RelativeUncertaintyPercent is not null || request.RelativeUncertaintyAtZero))
            errors["policy"] = ["Enable at least one result form with valid uncertainty/threshold configuration."];
        if (errors.Count != 0) return Results.ValidationProblem(errors);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        if (!await ResidueReview.AuthorizeAsync(connection, transaction, actor, Permissions.ResiduePolicyManage, null, ct))
            return Results.Forbid();

        var methods = await AnalyticalMethodEndpoints.ReadAllAsync(connection, transaction, false, ct);
        var method = methods.SingleOrDefault(x => x.Id == request.MethodId);
        if (method is null || !method.IsActive || !string.Equals(method.Code, request.MethodCode.Trim(), StringComparison.Ordinal))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["methodId"] = ["Method policy must reference an active analytical method with matching code."] });

        var existing = await ReadMethodPoliciesAsync(connection, transaction, request.MethodId, ct);
        if (existing.Any(x => x.Id == request.Id) || existing.Any(x => x.VersionNo >= request.VersionNo) ||
            (request.SupersedesId is { } prev && !existing.Any(x => x.Id == prev)) ||
            (request.SupersedesId is not null && existing.Any(x => x.SupersedesId == request.SupersedesId)))
            return Conflict("Method policy ID/version or supersession conflicts with published history.");

        var databaseNow = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        var item = request with { MethodCode = method.Code, PublishedBy = actor, PublishedAt = databaseNow };
        return await ExecutePublishAsync(connection, transaction, tx, "catalog_publish_residue_method_policy", actor, item,
            $"/api/residue-method-policies/{item.Id}", ct);
    }

    // -------------------------------------------------------------------------
    // Mass-Conservation Defaults (Layer 1)
    // -------------------------------------------------------------------------
    private static async Task<IResult> ListMassDefaultsAsync(HttpContext http, NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var scope = await ResidueReview.ReadScopeAsync(http, connection, null, ct);
        if (!scope.Allowed) return Results.Forbid();
        Guid? commodityId = null;
        if (http.Request.Query.TryGetValue("commodityId", out var raw) && raw.Count == 1 && !string.IsNullOrWhiteSpace(raw[0]))
        {
            if (!Guid.TryParse(raw[0], out var parsed)) return Results.BadRequest();
            commodityId = parsed;
        }
        var items = await ReadMassDefaultsAsync(connection, null, commodityId, ct);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> GetMassDefaultAsync(Guid id, HttpContext http, NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var scope = await ResidueReview.ReadScopeAsync(http, connection, null, ct);
        if (!scope.Allowed) return Results.Forbid();
        var item = await ReadMassDefaultByIdAsync(connection, null, id, ct);
        return item is null ? Results.NotFound() : Results.Ok(item);
    }

    private static async Task<IResult> PublishMassDefaultAsync(ResidueMassDefaultVersion request, HttpContext http,
        AppDbContext db, CancellationToken ct)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        var errors = ResidueReview.ValidateLightweight(request.Id, request.EffectiveFrom, request.EffectiveTo,
            request.EvidenceRef, request.Note);
        if (request.CommodityId == Guid.Empty) errors["commodityId"] = ["Commodity ID is required."];
        if (request.VersionNo < 1) errors["versionNo"] = ["Positive version number required."];
        if (request.Steps is null || request.Steps.Count == 0)
            errors["steps"] = ["At least one mass-conservation step is required."];
        else
            ResidueReview.ValidateSteps(request.Steps, "steps", chemicalOnly: false, massOnly: true, requireUnitFactor: true, errors);
        if (errors.Count != 0) return Results.ValidationProblem(errors);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        if (!await ResidueReview.AuthorizeAsync(connection, transaction, actor, Permissions.ResiduePolicyManage, null, ct))
            return Results.Forbid();
        if (!await db.Commodities.AnyAsync(x => x.Id == request.CommodityId, ct))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["commodityId"] = ["Commodity must exist."] });

        var existing = await ReadMassDefaultsAsync(connection, transaction, request.CommodityId, ct);
        if (existing.Any(x => x.Id == request.Id) || existing.Any(x => x.VersionNo >= request.VersionNo) ||
            (request.SupersedesId is { } prev && !existing.Any(x => x.Id == prev)) ||
            (request.SupersedesId is not null && existing.Any(x => x.SupersedesId == request.SupersedesId)))
            return Conflict("Mass-conservation default ID/version or supersession conflicts with published history.");

        var databaseNow = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        var item = request with { PublishedBy = actor, PublishedAt = databaseNow };
        return await ExecutePublishAsync(connection, transaction, tx, "catalog_publish_residue_mass_default", actor, item,
            $"/api/residue-mass-defaults/{item.Id}", ct);
    }

    // -------------------------------------------------------------------------
    // Substance Processing Factors (Layer 3: System & Company Override)
    // -------------------------------------------------------------------------
    private static async Task<IResult> ListSubstanceFactorsAsync(HttpContext http, NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var scope = await ResidueReview.ReadScopeAsync(http, connection, null, ct);
        if (!scope.Allowed) return Results.Forbid();
        Guid? commodityId = null, substanceId = null;
        if (http.Request.Query.TryGetValue("commodityId", out var rawC) && rawC.Count == 1 && !string.IsNullOrWhiteSpace(rawC[0]))
        {
            if (!Guid.TryParse(rawC[0], out var parsed)) return Results.BadRequest();
            commodityId = parsed;
        }
        if (http.Request.Query.TryGetValue("substanceId", out var rawS) && rawS.Count == 1 && !string.IsNullOrWhiteSpace(rawS[0]))
        {
            if (!Guid.TryParse(rawS[0], out var parsed)) return Results.BadRequest();
            substanceId = parsed;
        }
        var items = await ReadFactorsAsync(connection, null, scope.CompanyId, ct, commodityId, substanceId);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> GetSubstanceFactorAsync(Guid id, HttpContext http, NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var scope = await ResidueReview.ReadScopeAsync(http, connection, null, ct);
        if (!scope.Allowed) return Results.Forbid();
        var item = await ReadFactorByIdAsync(connection, null, id, scope.CompanyId, ct);
        return item is null ? Results.NotFound() : Results.Ok(item);
    }

    private static async Task<IResult> PublishSubstanceFactorAsync(ResidueSubstanceFactorVersion request, HttpContext http,
        AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        var permission = request.CompanyId is null ? Permissions.ResiduePolicyManage : Permissions.ResidueCompanyPolicyManage;
        if (!await ResidueReview.AuthorizeAsync(connection, transaction, actor, permission, request.CompanyId, ct))
            return Results.Forbid();

        var now = clock.GetUtcNow();
        var errors = request.CompanyId is not null
            ? ResidueReview.Validate(request.Id, request.EffectiveFrom, request.EffectiveTo,
                request.EvidenceRef, request.ApplicabilityStatement, request.ReviewedBy, request.ReviewAuthority,
                request.ReviewedAt, now)
            : ResidueReview.ValidateLightweight(request.Id, request.EffectiveFrom, request.EffectiveTo,
                request.EvidenceRef, request.Note);

        if (request.CompanyId == Guid.Empty)
            errors["companyId"] = ["Use null for system scope or an explicit owning company."];
        if (request.CommodityId == Guid.Empty || request.SubstanceId == Guid.Empty || request.VersionNo < 1 ||
            string.IsNullOrWhiteSpace(request.ResidueDefinition) || request.Unit != "mg/kg" ||
            request.DecimalPlaces is < 0 or > 18 || !request.AsReceivedConfirmed)
            errors["applicability"] = ["Valid commodity, substance, positive version, residue definition, mg/kg, precision 0..18 and as-received confirmation required."];

        ResidueReview.ValidateSteps(request.Steps, "steps", chemicalOnly: true, massOnly: false, requireUnitFactor: false, errors);
        ResidueReview.ValidateSteps(request.MassOverrides, "massOverrides", chemicalOnly: false, massOnly: true, requireUnitFactor: false, errors);
        if (request.Steps is not null && request.MassOverrides is not null)
        {
            if (request.Steps.Count + request.MassOverrides.Count == 0)
                errors["steps"] = ["At least one chemical processing step or mass-conservation override is required."];
            else if (request.Steps.Select(s => s.Id).Intersect(request.MassOverrides.Select(m => m.Id)).Any())
                errors["steps"] = ["Step IDs must be unique across chemical steps and mass overrides."];
        }
        if (errors.Count != 0) return Results.ValidationProblem(errors);
        if (!await db.ActiveSubstances.AnyAsync(x => x.Id == request.SubstanceId, ct) ||
            !await db.Commodities.AnyAsync(x => x.Id == request.CommodityId, ct))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["substanceId"] = ["Substance and commodity must exist."] });

        var allVisible = await ReadFactorsAsync(connection, transaction, request.CompanyId, ct);
        var prior = allVisible.Where(x => x.CompanyId == request.CompanyId &&
            x.CommodityId == request.CommodityId && x.SubstanceId == request.SubstanceId).ToArray();
        if (allVisible.Any(x => x.Id == request.Id) || prior.Any(x => x.VersionNo >= request.VersionNo) ||
            (request.SupersedesId is { } prev && !prior.Any(x => x.Id == prev)) ||
            (request.SupersedesId is not null && prior.Any(x => x.SupersedesId == request.SupersedesId)))
            return Conflict("Substance factor ID/version or supersession conflicts with published history.");

        var databaseNow = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        var item = request with { PublishedBy = actor, PublishedAt = databaseNow };
        return await ExecutePublishAsync(connection, transaction, tx, "catalog_publish_residue_factor", actor, item,
            $"/api/residue-substance-factors/{item.Id}", ct);
    }

    // -------------------------------------------------------------------------
    // Commodity Policy Packs (Layer 4a)
    // -------------------------------------------------------------------------
    private static async Task<IResult> ListPacksAsync(HttpContext http, NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var scope = await ResidueReview.ReadScopeAsync(http, connection, null, ct);
        if (!scope.Allowed) return Results.Forbid();

        Guid? commodityId = null;
        if (http.Request.Query.TryGetValue("commodityId", out var rawC) && rawC.Count == 1 && !string.IsNullOrWhiteSpace(rawC[0]))
        {
            if (!Guid.TryParse(rawC[0], out var parsed)) return Results.BadRequest();
            commodityId = parsed;
        }
        var codeFilter = http.Request.Query.TryGetValue("code", out var rawCode) && rawCode.Count == 1 && !string.IsNullOrWhiteSpace(rawCode[0])
            ? rawCode[0]!.Trim() : null;

        var items = await ReadPackDetailsAsync(connection, null, ct, commodityId, codeFilter);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> GetPackAsync(Guid id, HttpContext http, NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var scope = await ResidueReview.ReadScopeAsync(http, connection, null, ct);
        if (!scope.Allowed) return Results.Forbid();
        var item = await ReadPackDetailByIdAsync(connection, null, id, ct);
        return item is null ? Results.NotFound() : Results.Ok(item);
    }

    private static async Task<IResult> PublishPackAsync(ResiduePackVersion request, HttpContext http,
        AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        var now = clock.GetUtcNow();
        var errors = ResidueReview.Validate(request.Id, request.EffectiveFrom, request.EffectiveTo,
            request.EvidenceRef, request.ApplicabilityStatement, request.ReviewedBy, request.ReviewAuthority,
            request.ReviewedAt, now);
        var code = request.Code?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(code) || code.Length > 100 || request.VersionNo < 1)
            errors["code"] = ["Pack code (1..100 characters) and positive version required."];
        if (request.CommodityId == Guid.Empty || request.MassDefaultVersionId == Guid.Empty || !request.AsReceivedConfirmed)
            errors["commodityId"] = ["Commodity, mass default version and as-received confirmation are required."];
        if (request.MethodPolicyVersionIds is null || request.FactorVersionIds is null || request.FactorVersionIds.Count == 0)
            errors["factorVersionIds"] = ["At least one system substance factor version is required."];
        if (errors.Count != 0 || request.MethodPolicyVersionIds is null || request.FactorVersionIds is null) return Results.ValidationProblem(errors);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        if (!await ResidueReview.AuthorizeAsync(connection, transaction, actor, Permissions.ResiduePolicyManage, null, ct))
            return Results.Forbid();
        if (!await db.Commodities.AnyAsync(x => x.Id == request.CommodityId, ct))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["commodityId"] = ["Commodity must exist."] });

        var existingPacks = await ReadPacksAsync(connection, transaction, ct);
        var prior = existingPacks.Where(x => x.Code == code).ToArray();
        if (existingPacks.Any(x => x.Id == request.Id) ||
            prior.Any(x => x.CommodityId != request.CommodityId) ||
            prior.Any(x => x.VersionNo >= request.VersionNo) ||
            (request.SupersedesId is { } prev && !prior.Any(x => x.Id == prev)) ||
            (request.SupersedesId is not null && prior.Any(x => x.SupersedesId == request.SupersedesId)))
            return Conflict("Policy pack ID/version, commodity scope, or supersession conflicts with history.");

        var massDefaults = await ReadMassDefaultsAsync(connection, transaction, request.CommodityId, ct);
        if (!massDefaults.Any(x => x.Id == request.MassDefaultVersionId))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["massDefaultVersionId"] = ["Mass-conservation default must exist for this commodity."] });

        var methodPolicies = (await ReadMethodPoliciesAsync(connection, transaction, null, ct)).ToDictionary(x => x.Id);
        if (request.MethodPolicyVersionIds.Distinct().Count() != request.MethodPolicyVersionIds.Count ||
            request.MethodPolicyVersionIds.Any(id => !methodPolicies.ContainsKey(id)) ||
            request.MethodPolicyVersionIds.Select(id => methodPolicies[id].MethodId).Distinct().Count() != request.MethodPolicyVersionIds.Count)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["methodPolicyVersionIds"] = ["Pinned method policies must exist and contain at most one policy per analytical method."] });

        var systemFactors = (await ReadFactorsAsync(connection, transaction, null, ct)).Where(x => x.CompanyId is null).ToDictionary(x => x.Id);
        if (request.FactorVersionIds.Distinct().Count() != request.FactorVersionIds.Count ||
            request.FactorVersionIds.Any(id => !systemFactors.TryGetValue(id, out var fv) || fv.CommodityId != request.CommodityId) ||
            request.FactorVersionIds.Select(id => systemFactors[id].SubstanceId).Distinct().Count() != request.FactorVersionIds.Count)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["factorVersionIds"] = ["Pinned factors must be system-scoped, match pack commodity, and be unique per substance."] });

        var databaseNow = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        var item = request with { Code = code, PublishedBy = actor, PublishedAt = databaseNow };
        var publishResult = await ExecutePublishAsync(connection, transaction, tx, "catalog_publish_residue_pack", actor, item,
            $"/api/residue-packs/{item.Id}", ct, returnDetail: () => BuildPackDetail(item, massDefaults, methodPolicies, systemFactors));
        return publishResult;
    }

    // -------------------------------------------------------------------------
    // Company Pack Adoptions (Layer 4b)
    // -------------------------------------------------------------------------
    private static async Task<IResult> ListAdoptionsAsync(HttpContext http, NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var scope = await ResidueReview.ReadScopeAsync(http, connection, null, ct);
        if (!scope.Allowed || scope.CompanyId is null) return Results.Forbid();
        var items = await ReadAdoptionDetailsAsync(connection, null, scope.CompanyId.Value, ct);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> GetAdoptionAsync(Guid id, HttpContext http, NpgsqlDataSource dataSource, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        var scope = await ResidueReview.ReadScopeAsync(http, connection, null, ct);
        if (!scope.Allowed || scope.CompanyId is null) return Results.Forbid();
        var item = await ReadAdoptionDetailByIdAsync(connection, null, scope.CompanyId.Value, id, ct);
        return item is null ? Results.NotFound() : Results.Ok(item);
    }

    private static async Task<IResult> PublishAdoptionAsync(ResiduePackAdoptionVersion request, HttpContext http,
        AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        var now = clock.GetUtcNow();
        var errors = ResidueReview.Validate(request.Id, request.EffectiveFrom, request.EffectiveTo,
            request.EvidenceRef, request.ApplicabilityStatement, request.ReviewedBy, request.ReviewAuthority,
            request.ReviewedAt, now);
        var packCode = request.PackCode?.Trim() ?? "";
        if (request.CompanyId == Guid.Empty || string.IsNullOrWhiteSpace(packCode) || packCode.Length > 100 || request.VersionNo < 1)
            errors["packCode"] = ["Company ID, pack code (1..100 characters) and positive version required."];
        if (request.PackVersionId == Guid.Empty)
            errors["packVersionId"] = ["Pack version ID is required."];
        if (request.OverrideFactorVersionIds is null)
            errors["overrideFactorVersionIds"] = ["Override factor ID list is required (empty array when adopting without overrides)."];
        if (errors.Count != 0 || request.OverrideFactorVersionIds is null) return Results.ValidationProblem(errors);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        if (!await ResidueReview.AuthorizeAsync(connection, transaction, actor, Permissions.ResidueCompanyPolicyManage, request.CompanyId, ct))
            return Results.Forbid();

        var existingAdoptions = await ReadAdoptionsAsync(connection, transaction, request.CompanyId, ct);
        var priorById = existingAdoptions.SingleOrDefault(x => x.Id == request.Id);
        if (priorById is not null)
        {
            var normalizedReq = request with { PackCode = packCode, PublishedBy = null, PublishedAt = null };
            var normalizedStored = priorById with { PublishedBy = null, PublishedAt = null };
            if (priorById.PublishedBy != actor ||
                normalizedStored.CompanyId != normalizedReq.CompanyId ||
                normalizedStored.PackCode != normalizedReq.PackCode ||
                normalizedStored.PackVersionId != normalizedReq.PackVersionId ||
                normalizedStored.VersionNo != normalizedReq.VersionNo ||
                normalizedStored.SupersedesId != normalizedReq.SupersedesId ||
                !normalizedStored.OverrideFactorVersionIds.SequenceEqual(normalizedReq.OverrideFactorVersionIds) ||
                normalizedStored.EffectiveFrom != normalizedReq.EffectiveFrom ||
                normalizedStored.EffectiveTo != normalizedReq.EffectiveTo ||
                normalizedStored.EvidenceRef != normalizedReq.EvidenceRef ||
                normalizedStored.ApplicabilityStatement != normalizedReq.ApplicabilityStatement ||
                normalizedStored.ReviewedBy != normalizedReq.ReviewedBy ||
                normalizedStored.ReviewAuthority != normalizedReq.ReviewAuthority ||
                normalizedStored.ReviewedAt != normalizedReq.ReviewedAt)
                return Conflict("Adoption ID already records a different reviewed publication.");

            var replayDetail = (await ReadAdoptionDetailsAsync(connection, transaction, request.CompanyId, ct)).Single(x => x.Id == priorById.Id);
            await tx.CommitAsync(ct);
            return Results.Created($"/api/residue-pack-adoptions/{replayDetail.Id}", replayDetail);
        }

        var packDetail = (await ReadPackDetailsAsync(connection, transaction, ct)).SingleOrDefault(x => x.Id == request.PackVersionId);
        if (packDetail is null || !string.Equals(packDetail.Code, packCode, StringComparison.Ordinal))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["packVersionId"] = ["Target commodity policy pack version not found or code mismatch."] });

        var series = existingAdoptions.Where(x => x.PackCode == packCode).ToArray();
        if (series.Any(x => x.VersionNo >= request.VersionNo) ||
            (request.SupersedesId is { } prev && !series.Any(x => x.Id == prev)) ||
            (request.SupersedesId is not null && series.Any(x => x.SupersedesId == request.SupersedesId)))
            return Conflict("Pack adoption version or supersession conflicts with history.");

        var companyFactors = (await ReadFactorsAsync(connection, transaction, request.CompanyId, ct))
            .Where(x => x.CompanyId == request.CompanyId)
            .ToDictionary(x => x.Id);
        if (request.OverrideFactorVersionIds.Distinct().Count() != request.OverrideFactorVersionIds.Count ||
            request.OverrideFactorVersionIds.Any(id => !companyFactors.TryGetValue(id, out var ov) || ov.CommodityId != packDetail.CommodityId) ||
            request.OverrideFactorVersionIds.Select(id => companyFactors[id].SubstanceId).Distinct().Count() != request.OverrideFactorVersionIds.Count)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["overrideFactorVersionIds"] = ["Company overrides must belong to this company, match pack commodity, and be unique per substance."] });

        var packFactorsBySubstance = packDetail.Factors.ToDictionary(x => x.SubstanceId);
        foreach (var overrideId in request.OverrideFactorVersionIds)
        {
            var ov = companyFactors[overrideId];
            if (packFactorsBySubstance.TryGetValue(ov.SubstanceId, out var sys) &&
                !string.Equals(ov.ResidueDefinition, sys.ResidueDefinition, StringComparison.Ordinal))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["overrideFactorVersionIds"] = ["Company override must retain the pack substance's residue definition."] });
        }

        var databaseNow = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        var item = request with { PackCode = packCode, PublishedBy = actor, PublishedAt = databaseNow };
        return await ExecutePublishAsync(connection, transaction, tx, "catalog_publish_residue_pack_adoption", actor, item,
            $"/api/residue-pack-adoptions/{item.Id}", ct,
            returnDetail: () => BuildAdoptionDetail(item, packDetail, companyFactors));
    }

    // -------------------------------------------------------------------------
    // Shared SQL Helpers
    // -------------------------------------------------------------------------
    private static async Task<IResult> ExecutePublishAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction,
        IDbContextTransaction efTx, string functionName, Guid actor, T item, string location, CancellationToken ct,
        Func<object>? returnDetail = null)
    {
        await using var cmd = new NpgsqlCommand($"SELECT grainledger.{functionName}($1,$2)", connection, transaction);
        cmd.Parameters.AddWithValue(actor);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(item));
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
            await efTx.CommitAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict("ID, version or supersession conflicts with published history.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return Results.Forbid();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidParameterValue)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["payload"] = [ex.MessageText] });
        }
        return Results.Created(location, returnDetail is null ? item! : returnDetail());
    }

    private static IResult Conflict(string title) => Results.Problem(statusCode: 409, title: title,
        extensions: new Dictionary<string, object?> { ["code"] = "RESIDUE_PUBLICATION_CONFLICT" });

    private static async Task<List<ResidueMethodPolicyVersion>> ReadMethodPoliciesAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid? methodId, CancellationToken ct, Guid[]? ids = null)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT payload::text FROM grainledger.catalog_residue_method_policy_versions
            WHERE ($1::uuid IS NULL OR method_id = $1)
              AND ($2::uuid[] IS NULL OR id = ANY($2))
            ORDER BY method_id, version_no
            """, connection, tx);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)methodId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = (object?)ids ?? DBNull.Value });
        var list = new List<ResidueMethodPolicyVersion>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(JsonSerializer.Deserialize<ResidueMethodPolicyVersion>(reader.GetString(0))!);
        return list;
    }

    private static async Task<ResidueMethodPolicyVersion?> ReadMethodPolicyByIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid id, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT payload::text FROM grainledger.catalog_residue_method_policy_versions WHERE id = $1", connection, tx);
        cmd.Parameters.AddWithValue(id);
        var payload = await cmd.ExecuteScalarAsync(ct) as string;
        return payload is null ? null : JsonSerializer.Deserialize<ResidueMethodPolicyVersion>(payload);
    }

    private static async Task<List<ResidueMassDefaultVersion>> ReadMassDefaultsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid? commodityId, CancellationToken ct, Guid[]? ids = null)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT payload::text FROM grainledger.catalog_residue_mass_default_versions
            WHERE ($1::uuid IS NULL OR commodity_id = $1)
              AND ($2::uuid[] IS NULL OR id = ANY($2))
            ORDER BY commodity_id, version_no
            """, connection, tx);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)commodityId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = (object?)ids ?? DBNull.Value });
        var list = new List<ResidueMassDefaultVersion>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(JsonSerializer.Deserialize<ResidueMassDefaultVersion>(reader.GetString(0))!);
        return list;
    }

    private static async Task<ResidueMassDefaultVersion?> ReadMassDefaultByIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid id, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT payload::text FROM grainledger.catalog_residue_mass_default_versions WHERE id = $1", connection, tx);
        cmd.Parameters.AddWithValue(id);
        var payload = await cmd.ExecuteScalarAsync(ct) as string;
        return payload is null ? null : JsonSerializer.Deserialize<ResidueMassDefaultVersion>(payload);
    }

    private static async Task<List<ResidueSubstanceFactorVersion>> ReadFactorsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid? companyId, CancellationToken ct, Guid? commodityId = null, Guid? substanceId = null, Guid[]? ids = null)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT payload::text FROM grainledger.catalog_residue_factor_versions
            WHERE (company_id IS NULL OR company_id = $1)
              AND ($2::uuid IS NULL OR commodity_id = $2)
              AND ($3::uuid IS NULL OR substance_id = $3)
              AND ($4::uuid[] IS NULL OR id = ANY($4))
            ORDER BY commodity_id, substance_id, company_id NULLS FIRST, version_no
            """, connection, tx);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)companyId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)commodityId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)substanceId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = (object?)ids ?? DBNull.Value });
        var list = new List<ResidueSubstanceFactorVersion>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(JsonSerializer.Deserialize<ResidueSubstanceFactorVersion>(reader.GetString(0))!);
        return list;
    }

    private static async Task<ResidueSubstanceFactorVersion?> ReadFactorByIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid id, Guid? companyId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT payload::text FROM grainledger.catalog_residue_factor_versions
            WHERE id = $1 AND (company_id IS NULL OR company_id = $2)
            """, connection, tx);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)companyId ?? DBNull.Value });
        var payload = await cmd.ExecuteScalarAsync(ct) as string;
        return payload is null ? null : JsonSerializer.Deserialize<ResidueSubstanceFactorVersion>(payload);
    }

    private static async Task<List<ResiduePackVersion>> ReadPacksAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, CancellationToken ct, Guid? commodityId = null, string? code = null)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT payload::text FROM grainledger.catalog_residue_pack_versions
            WHERE ($1::uuid IS NULL OR commodity_id = $1)
              AND ($2::text IS NULL OR code = $2)
            ORDER BY code, version_no
            """, connection, tx);
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)commodityId ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Text, Value = (object?)code ?? DBNull.Value });
        var list = new List<ResiduePackVersion>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(JsonSerializer.Deserialize<ResiduePackVersion>(reader.GetString(0))!);
        return list;
    }

    private static async Task<ResiduePackVersion?> ReadPackByIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid id, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT payload::text FROM grainledger.catalog_residue_pack_versions WHERE id = $1", connection, tx);
        cmd.Parameters.AddWithValue(id);
        var payload = await cmd.ExecuteScalarAsync(ct) as string;
        return payload is null ? null : JsonSerializer.Deserialize<ResiduePackVersion>(payload);
    }

    private static async Task<List<ResiduePackDetail>> ReadPackDetailsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, CancellationToken ct, Guid? commodityId = null, string? code = null)
    {
        var packs = await ReadPacksAsync(connection, tx, ct, commodityId, code);
        return await HydratePackDetailsAsync(connection, tx, packs, ct);
    }

    private static async Task<ResiduePackDetail?> ReadPackDetailByIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid id, CancellationToken ct)
    {
        var pack = await ReadPackByIdAsync(connection, tx, id, ct);
        if (pack is null) return null;
        return (await HydratePackDetailsAsync(connection, tx, [pack], ct)).Single();
    }

    private static async Task<List<ResiduePackDetail>> HydratePackDetailsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, List<ResiduePackVersion> packs, CancellationToken ct)
    {
        if (packs.Count == 0) return [];
        var massIds = packs.Select(p => p.MassDefaultVersionId).Distinct().ToArray();
        var methodPolicyIds = packs.SelectMany(p => p.MethodPolicyVersionIds).Distinct().ToArray();
        var factorIds = packs.SelectMany(p => p.FactorVersionIds).Distinct().ToArray();
        var massDefaults = massIds.Length == 0 ? [] : await ReadMassDefaultsAsync(connection, tx, null, ct, massIds);
        var methodPolicies = methodPolicyIds.Length == 0
            ? new Dictionary<Guid, ResidueMethodPolicyVersion>()
            : (await ReadMethodPoliciesAsync(connection, tx, null, ct, methodPolicyIds)).ToDictionary(x => x.Id);
        var systemFactors = factorIds.Length == 0
            ? new Dictionary<Guid, ResidueSubstanceFactorVersion>()
            : (await ReadFactorsAsync(connection, tx, null, ct, ids: factorIds)).Where(x => x.CompanyId is null).ToDictionary(x => x.Id);
        return packs.Select(p => BuildPackDetail(p, massDefaults, methodPolicies, systemFactors)).ToList();
    }

    private static ResiduePackDetail BuildPackDetail(ResiduePackVersion pack,
        IReadOnlyCollection<ResidueMassDefaultVersion> massDefaults,
        IReadOnlyDictionary<Guid, ResidueMethodPolicyVersion> methodPolicies,
        IReadOnlyDictionary<Guid, ResidueSubstanceFactorVersion> systemFactors) =>
        new(pack.Id, pack.Code, pack.CommodityId, pack.VersionNo, pack.SupersedesId,
            pack.MassDefaultVersionId, pack.MethodPolicyVersionIds, pack.FactorVersionIds,
            pack.AsReceivedConfirmed, pack.EffectiveFrom, pack.EffectiveTo,
            pack.EvidenceRef, pack.ApplicabilityStatement, pack.ReviewedBy, pack.ReviewAuthority,
            pack.ReviewedAt, pack.PublishedBy, pack.PublishedAt,
            massDefaults.SingleOrDefault(x => x.Id == pack.MassDefaultVersionId),
            pack.MethodPolicyVersionIds.Where(methodPolicies.ContainsKey).Select(id => methodPolicies[id]).ToArray(),
            pack.FactorVersionIds.Where(systemFactors.ContainsKey).Select(id => systemFactors[id]).ToArray());

    private static async Task<List<ResiduePackAdoptionVersion>> ReadAdoptionsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid companyId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT payload::text FROM grainledger.catalog_residue_pack_adoptions
            WHERE company_id = $1
            ORDER BY pack_code, version_no
            """, connection, tx);
        cmd.Parameters.AddWithValue(companyId);
        var list = new List<ResiduePackAdoptionVersion>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(JsonSerializer.Deserialize<ResiduePackAdoptionVersion>(reader.GetString(0))!);
        return list;
    }

    private static async Task<ResiduePackAdoptionVersion?> ReadAdoptionByIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid companyId, Guid id, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT payload::text FROM grainledger.catalog_residue_pack_adoptions
            WHERE id = $1 AND company_id = $2
            """, connection, tx);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(companyId);
        var payload = await cmd.ExecuteScalarAsync(ct) as string;
        return payload is null ? null : JsonSerializer.Deserialize<ResiduePackAdoptionVersion>(payload);
    }

    private static async Task<List<ResiduePackAdoptionDetail>> ReadAdoptionDetailsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid companyId, CancellationToken ct)
    {
        var adoptions = await ReadAdoptionsAsync(connection, tx, companyId, ct);
        return await HydrateAdoptionDetailsAsync(connection, tx, companyId, adoptions, ct);
    }

    private static async Task<ResiduePackAdoptionDetail?> ReadAdoptionDetailByIdAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid companyId, Guid id, CancellationToken ct)
    {
        var adoption = await ReadAdoptionByIdAsync(connection, tx, companyId, id, ct);
        if (adoption is null) return null;
        return (await HydrateAdoptionDetailsAsync(connection, tx, companyId, [adoption], ct)).Single();
    }

    private static async Task<List<ResiduePackAdoptionDetail>> HydrateAdoptionDetailsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? tx, Guid companyId, List<ResiduePackAdoptionVersion> adoptions, CancellationToken ct)
    {
        if (adoptions.Count == 0) return [];
        var packIds = adoptions.Select(a => a.PackVersionId).Distinct().ToArray();
        var overrideIds = adoptions.SelectMany(a => a.OverrideFactorVersionIds).Distinct().ToArray();
        var packList = new List<ResiduePackVersion>();
        await using (var cmd = new NpgsqlCommand("SELECT payload::text FROM grainledger.catalog_residue_pack_versions WHERE id = ANY($1)", connection, tx))
        {
            cmd.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = packIds });
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) packList.Add(JsonSerializer.Deserialize<ResiduePackVersion>(reader.GetString(0))!);
        }
        var packs = (await HydratePackDetailsAsync(connection, tx, packList, ct)).ToDictionary(x => x.Id);
        var companyFactors = overrideIds.Length == 0
            ? new Dictionary<Guid, ResidueSubstanceFactorVersion>()
            : (await ReadFactorsAsync(connection, tx, companyId, ct, ids: overrideIds))
                .Where(x => x.CompanyId == companyId).ToDictionary(x => x.Id);
        return adoptions.Select(a => BuildAdoptionDetail(a, packs.GetValueOrDefault(a.PackVersionId), companyFactors)).ToList();
    }

    private static ResiduePackAdoptionDetail BuildAdoptionDetail(ResiduePackAdoptionVersion adoption,
        ResiduePackDetail? pack, IReadOnlyDictionary<Guid, ResidueSubstanceFactorVersion> companyFactors) =>
        new(adoption.Id, adoption.CompanyId, adoption.PackCode, adoption.PackVersionId,
            adoption.VersionNo, adoption.SupersedesId, adoption.OverrideFactorVersionIds,
            adoption.EffectiveFrom, adoption.EffectiveTo,
            adoption.EvidenceRef, adoption.ApplicabilityStatement, adoption.ReviewedBy, adoption.ReviewAuthority,
            adoption.ReviewedAt, adoption.PublishedBy, adoption.PublishedAt,
            pack,
            adoption.OverrideFactorVersionIds.Where(companyFactors.ContainsKey).Select(id => companyFactors[id]).ToArray());
}
