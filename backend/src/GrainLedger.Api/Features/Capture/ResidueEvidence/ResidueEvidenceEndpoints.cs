using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using GrainLedger.Api.Features.Catalogs;
using GrainLedger.Api.Features.Identity;
using GrainLedger.Api.Features.Ledger;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace GrainLedger.Api.Features.Capture;

public static class ResidueEvidenceEndpoints
{
    public static IEndpointRouteBuilder MapResidueEvidenceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var groups = endpoints.MapGroup("/api/residue-source-groups").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Reviewed source residue fallback");
        groups.MapPost("", PublishGroupAsync).RequireAuthorization("residue.evidence.manage");
        groups.MapGet("", ListGroupsAsync);
        groups.MapGet("/{id:guid}", (Guid id, HttpContext http, ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct) =>
            ListAsync<ResidueSourceGroupVersion>(http, access, db, clock, "residue_source_group_versions", ct, id));
        var selections = endpoints.MapGroup("/api/residue-report-selections").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Reviewed residue evidence selection");
        selections.MapPost("", PublishSelectionAsync).RequireAuthorization("residue.evidence.manage");
        selections.MapGet("", (HttpContext http, ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct) =>
            ListSelectionsAsync(http, access, db, clock, ct));
        selections.MapGet("/{id:guid}", (Guid id, HttpContext http, ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct) =>
            ListSelectionsAsync(http, access, db, clock, ct, id));
        return endpoints;
    }

    private static async Task<IResult> PublishGroupAsync(ResidueSourceGroupVersion request, HttpContext http,
        AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var errors = Review(request.Id, request.EffectiveFrom, request.EffectiveTo, request.EvidenceRef,
            request.ApplicabilityStatement, request.ReviewedBy, request.ReviewAuthority, request.ReviewedAt, now);
        if (request.CompanyId == Guid.Empty || request.SubstanceId == Guid.Empty || request.VersionNo < 1 ||
            string.IsNullOrWhiteSpace(request.Code) || request.Code.Length > 100)
            errors["code"] = ["Explicit company, substance, code and positive version required."];
        if (request.SourceIds is not { Length: > 0 and <= 1000 } || request.SourceIds.Any(x => x == Guid.Empty) ||
            request.SourceIds.Distinct().Count() != request.SourceIds.Length)
            errors["sourceIds"] = ["Supply 1..1000 distinct Capture source IDs, not Ledger lot IDs."];
        if (request.SupportingResultIds is null || request.SupportingResultIds.Length > 1000 ||
            request.SupportingResultIds.Any(x => x == Guid.Empty) || request.SupportingResultIds.Distinct().Count() != request.SupportingResultIds.Length)
            errors["supportingResultIds"] = ["Supply distinct confirmed supporting result IDs, or an empty array for external reviewed evidence."];
        if (request.ProductStage != "RAW_PADDY" || request.ProductIdentity != "RAW_PADDY" ||
            string.IsNullOrWhiteSpace(request.ResidueDefinition))
            errors["productStage"] = ["Explicit procurement RAW_PADDY material and residue definition required."];
        if (request.SchemaVersion != 3 || !request.AsReceivedConfirmed || string.IsNullOrWhiteSpace(request.PackCode))
            errors["packCode"] = ["Schema 3, as-received confirmation and an adopted pack code are required."];
        if (!ResidueReview.Interval(request.Lower, request.Upper) || request.Unit != "mg/kg" || request.DecimalPlaces is < 0 or > 18)
            errors["interval"] = ["Reviewed nonnegative finite interval, mg/kg and approved precision 0..18 required. MRL or observed maximum alone does not establish a fallback bound."];
        if (request.Precedence is not ("DIRECT_FIRST" or "GROUP_FIRST" or "UNTESTED_ONLY"))
            errors["precedence"] = ["Explicit DIRECT_FIRST, GROUP_FIRST or UNTESTED_ONLY precedence required."];
        if (errors.Count != 0 || request.SourceIds is null || request.SupportingResultIds is null)
            return Results.ValidationProblem(errors);
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        if (!await ResidueReview.AuthorizeAsync(connection, transaction, actor, "residue.evidence.manage", request.CompanyId, ct)) return Results.Forbid();
        if (!await db.Database.SqlQuery<bool>($"SELECT EXISTS(SELECT 1 FROM grainledger.catalog_active_substances WHERE id={request.SubstanceId}) AS \"Value\"").SingleAsync(ct))
            return Invalid("substanceId", "Substance must exist in Catalog.");
        var sources = await (from source in db.SourceLots.AsNoTracking()
                             join item in db.ProcurementItems on source.ProcurementItemId equals item.Id
                             join procurement in db.Procurements on item.ProcurementId equals procurement.Id
                             where source.CompanyId == request.CompanyId && item.CompanyId == request.CompanyId &&
                                 procurement.CompanyId == request.CompanyId && request.SourceIds.Contains(source.Id)
                             select new { source.Id, procurement.ReceivedAt }).ToListAsync(ct);
        if (sources.Count != request.SourceIds.Length || sources.Any(x => x.ReceivedAt < request.EffectiveFrom ||
            request.EffectiveTo is { } end && x.ReceivedAt >= end))
            return Invalid("sourceIds", "Every explicit source must belong to this company and fall within the reviewed material receipt-time window.");
        var members = request.SourceIds.ToHashSet();
        var support = (await ConfirmedResultsAsync(db, request.CompanyId, request.SubstanceId, ct))
            .Where(x => members.Contains(x.SourceId)).Select(x => x.ResultId).ToHashSet();
        if (request.SupportingResultIds.Any(id => !support.Contains(id)))
            return Invalid("supportingResultIds", "Support must reference confirmed same-substance results from explicit group members.");
        var databaseNow = await db.Database.SqlQueryRaw<DateTimeOffset>(
            "SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        var sourcePacks = await ResolvePacksAsync(connection, transaction, request.CompanyId,
            request.SubstanceId, request.PackCode!, request.ResidueDefinition, request.SourceIds, databaseNow, ct);
        if (sourcePacks is null)
            return Invalid("packCode", "Each source requires one effective adopted policy pack with matching commodity and residue definition at receipt.");
        var history = await ResidueEvidenceReader.ReadPayloadsAsync<ResidueSourceGroupVersion>(connection, transaction,
            "residue_source_group_versions", request.CompanyId, databaseNow, ct);
        var prior = history.Where(x => x.Code == request.Code).ToArray();
        if (history.Any(x => x.Id == request.Id) || prior.Any(x => x.VersionNo >= request.VersionNo) ||
            prior.Any(x => x.SubstanceId != request.SubstanceId) ||
            request.SupersedesId is { } old && !prior.Any(x => x.Id == old && x.SubstanceId == request.SubstanceId) ||
            request.SupersedesId is not null && prior.Any(x => x.SupersedesId == request.SupersedesId))
            return Conflict("Group ID/version or reviewed supersession conflicts with history.");
        var itemToPublish = request with
        {
            PublishedBy = actor,
            PublishedAt = databaseNow,
            ProfileCode = $"PACK:{request.PackCode!.Trim()}:{request.SubstanceId}",
            PackCode = request.PackCode!.Trim(),
            SourceIds = request.SourceIds.Order().ToArray(),
            SupportingResultIds = request.SupportingResultIds.Order().ToArray(),
            PackBindings = sourcePacks.Select(x => x.Binding).OrderBy(x => x.SourceId).ToArray()
        };
        try
        {
            await PublishAsync(connection, transaction, "publish_residue_group", actor, itemToPublish, ct);
            await tx.CommitAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict("Group ID/version or reviewed supersession conflicts with history.");
        }
        return Results.Created($"/api/residue-source-groups/{request.Id}", itemToPublish);
    }

    private static async Task<IResult> PublishSelectionAsync(ResidueReportSelection request, HttpContext http,
        AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var errors = Review(request.Id, request.EffectiveFrom, request.EffectiveTo, request.EvidenceRef,
            request.ApplicabilityStatement, request.ReviewedBy, request.ReviewAuthority, request.ReviewedAt, now);
        if (request.CompanyId == Guid.Empty || request.SourceId == Guid.Empty || request.SubstanceId == Guid.Empty || request.SelectedResultId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.ResidueDefinition))
            errors["selection"] = ["Explicit company/source/substance/result and residue definition required."];
        if (request.SchemaVersion != 3 || !request.AsReceivedConfirmed || string.IsNullOrWhiteSpace(request.PackCode))
            errors["packCode"] = ["Schema 3, as-received confirmation and an adopted pack code are required."];
        if (request.SupersededResultIds is null || request.SupersededResultIds.Length > 1000 ||
            request.SupersededResultIds.Contains(request.SelectedResultId) || request.SupersededResultIds.Any(x => x == Guid.Empty) ||
            request.SupersededResultIds.Distinct().Count() != request.SupersededResultIds.Length)
            errors["supersededResultIds"] = ["Supply distinct reviewed superseded result IDs, excluding selected result; empty is valid."];
        if (request.AbsoluteUncertainty is not null && !ResidueReview.Number(request.AbsoluteUncertainty))
            errors["absoluteUncertainty"] = ["Use nonnegative decimal text normalized by documented domain review."];
        if (request.ReportingThreshold is not null && !ResidueReview.PositiveNumber(request.ReportingThreshold))
            errors["reportingThreshold"] = ["Use positive reviewed reporting threshold in the report concentration unit."];
        if (errors.Count != 0 || request.SupersededResultIds is null)
            return Results.ValidationProblem(errors);
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        if (!await ResidueReview.AuthorizeAsync(connection, transaction, actor, "residue.evidence.manage", request.CompanyId, ct)) return Results.Forbid();
        var candidates = (await ConfirmedResultsAsync(db, request.CompanyId, request.SubstanceId, ct)).Where(x => x.SourceId == request.SourceId).ToArray();
        if (!candidates.Any(x => x.ResultId == request.SelectedResultId) || request.SupersededResultIds.Any(id => !candidates.Any(x => x.ResultId == id)))
            return Invalid("selectedResultId", "Selected and superseded results must have confirmed same-company/source/substance associations.");
        var selectedRaw = await db.LabResults.AsNoTracking().SingleAsync(x => x.Id == request.SelectedResultId, ct);
        if (request.AbsoluteUncertainty is not null && (selectedRaw.ResultKind != "NUMERIC" || string.IsNullOrWhiteSpace(selectedRaw.Uncertainty)))
            return Invalid("absoluteUncertainty", "Normalized uncertainty requires numeric result with retained raw uncertainty evidence.");
        if (request.ReportingThreshold is not null && selectedRaw.ResultKind != "NOT_DETECTED")
            return Invalid("reportingThreshold", "Explicit reporting threshold applies only to NOT_DETECTED result.");
        var databaseNow = await db.Database.SqlQueryRaw<DateTimeOffset>(
            "SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        var bindings = await ResolvePacksAsync(connection, transaction, request.CompanyId, request.SubstanceId,
            request.PackCode!.Trim(), request.ResidueDefinition, [request.SourceId], databaseNow, ct,
            compiled => ResidueConcentration.CanonicalUnit(selectedRaw.Unit) == compiled.PrimaryFactor.Unit
                ? compiled.MethodPolicies.FirstOrDefault(mp => mp.IsActive && mp.Policy.MethodCode == selectedRaw.Method &&
                    (selectedRaw.ResultKind == "NUMERIC" && mp.Policy.NumericInterpretationKind is "NUMERIC_ABSOLUTE_UNCERTAINTY" or "NUMERIC_RELATIVE_UNCERTAINTY" ||
                     selectedRaw.ResultKind == "BELOW_LIMIT" && mp.Policy.BelowLimit ||
                     selectedRaw.ResultKind == "NOT_DETECTED" && mp.Policy.NdThresholdKind is not null))?.Policy.Id
                : null);
        if (bindings is null || bindings[0].MethodPolicyVersionId is null)
            return Invalid("packCode", "Source requires exactly one compatible adopted policy pack and active analytical method policy at receipt.");
        var history = await ResidueEvidenceReader.ReadPayloadsAsync<ResidueReportSelection>(connection, transaction,
            "residue_report_selections", request.CompanyId, databaseNow, ct);
        if (history.Any(x => x.Id == request.Id) || request.SupersedesId is { } old && !history.Any(x => x.Id == old &&
                x.SourceId == request.SourceId && x.SubstanceId == request.SubstanceId) ||
            request.SupersedesId is not null && history.Any(x => x.SupersedesId == request.SupersedesId))
            return Conflict("Selection ID or reviewed supersession conflicts with history.");
        var packCode = request.PackCode!.Trim();
        var item = request with
        {
            PublishedBy = actor,
            PublishedAt = databaseNow,
            SupersededResultIds = request.SupersededResultIds.Order().ToArray(),
            BindingReportId = null,
            PackCode = packCode,
            PackVersionId = bindings[0].Binding.PackVersionId,
            PackAdoptionId = bindings[0].Binding.PackAdoptionId,
            MethodPolicyVersionId = bindings[0].MethodPolicyVersionId,
            FactorVersionId = bindings[0].Binding.FactorVersionId,
            ProfileCode = $"PACK:{packCode}:{request.SubstanceId}",
            LaboratoryMethod = selectedRaw.Method,
            BindingRequest = null,
            BindingFingerprint = null,
            BindingNote = null
        };
        var response = (await SelectionResponsesAsync(db, request.CompanyId, [item], ct))[0];
        try
        {
            await PublishAsync(connection, transaction, "publish_residue_selection", actor, item, ct);
            await tx.CommitAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict("Selection ID or reviewed supersession conflicts with history.");
        }
        return Results.Created($"/api/residue-report-selections/{request.Id}", response);
    }

    private sealed record ResolvedPackBinding(ResiduePackBinding Binding, Guid? MethodPolicyVersionId);

    private static async Task<ResolvedPackBinding[]?> ResolvePacksAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid companyId, Guid substanceId,
        string packCode, string residueDefinition, Guid[] sourceIds, DateTimeOffset snapshotAt, CancellationToken ct,
        Func<CompiledResiduePolicy, Guid?>? matchMethodPolicy = null)
    {
        var sources = new List<(Guid Id, DateTimeOffset ReceivedAt, Guid CommodityId)>();
        await using (var command = new NpgsqlCommand("""
            SELECT sl.id, p.received_at, COALESCE(mapping.catalog_commodity_id, l.commodity_id)
            FROM grainledger.capture_source_lots sl
            JOIN grainledger.capture_procurement_items i ON i.id=sl.procurement_item_id AND i.company_id=sl.company_id
            JOIN grainledger.capture_procurements p ON p.id=i.procurement_id AND p.company_id=i.company_id
            JOIN grainledger.ledger_lots l ON l.id=sl.lot_id AND l.owner_id=sl.company_id
            LEFT JOIN grainledger.ledger_catalog_commodities mapping ON mapping.ledger_commodity_id=l.commodity_id
            WHERE sl.company_id=$1 AND sl.id=ANY($2)
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(companyId);
            command.Parameters.AddWithValue(sourceIds);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                sources.Add((reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetGuid(2)));
        }
        if (sources.Count != sourceIds.Length) return null;
        var policy = await new ResiduePolicyReader().ReadAsync(connection, transaction, companyId, [substanceId], snapshotAt, ct);
        var bindings = new List<ResolvedPackBinding>(sources.Count);
        foreach (var source in sources)
        {
            var resolution = ResidueEvidenceResolver.SelectPolicy(policy, companyId, source.ReceivedAt,
                source.CommodityId, substanceId, matchMethodPolicy is null ? packCode : null);
            var compatible = new List<(CompiledResiduePolicy Policy, Guid? MethodPolicyId)>();
            foreach (var candidate in resolution.Policies)
            {
                if (matchMethodPolicy is null)
                {
                    compatible.Add((candidate, null));
                }
                else if (matchMethodPolicy(candidate) is { } mpId)
                {
                    compatible.Add((candidate, mpId));
                }
            }
            if (resolution.Reason is not null || compatible.Count != 1 ||
                compatible[0].Policy.Pack.Code != packCode ||
                compatible[0].Policy.PrimaryFactor.ResidueDefinition != residueDefinition)
                return null;
            var chosen = compatible[0].Policy;
            bindings.Add(new ResolvedPackBinding(
                new ResiduePackBinding(source.Id, chosen.Pack.Id, chosen.Adoption.Id, chosen.PrimaryFactor.Id),
                compatible[0].MethodPolicyId));
        }
        return bindings.ToArray();
    }

    private sealed record ConfirmedResult(Guid ResultId, Guid SourceId);
    private static Task<List<ConfirmedResult>> ConfirmedResultsAsync(AppDbContext db, Guid companyId, Guid substanceId, CancellationToken ct) =>
        (from result in db.LabResults.AsNoTracking()
         join set in db.LabResultSets on result.ResultSetId equals set.Id
         join association in db.LabConfirmedAssociations on set.Id equals association.ResultSetId
         join confirmation in db.LabReportConfirmations on association.ConfirmationId equals confirmation.Id
         join sample in db.Samples on association.SampleId equals sample.Id
         where result.CompanyId == companyId && set.CompanyId == companyId && association.CompanyId == companyId &&
             confirmation.CompanyId == companyId && sample.CompanyId == companyId && result.SubstanceId == substanceId &&
             confirmation.ReportId == set.ReportId && confirmation.IdentityChecked && confirmation.TranscriptionChecked
         select new ConfirmedResult(result.Id, sample.SourceLotId)).ToListAsync(ct);

    private static Task<IResult> ListGroupsAsync(HttpContext http, ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct) =>
        ListAsync<ResidueSourceGroupVersion>(http, access, db, clock, "residue_source_group_versions", ct);
    private static Task<IResult> ListSelectionsAsync(HttpContext http, ICurrentAccess access, AppDbContext db, TimeProvider clock, CancellationToken ct, Guid? resourceId = null) =>
        ListAsync<ResidueReportSelection>(http, access, db, clock, "residue_report_selections", ct, resourceId);
    private static async Task<IResult> ListAsync<T>(HttpContext http, ICurrentAccess access, AppDbContext db,
        TimeProvider clock, string table, CancellationToken ct, Guid? resourceId = null) where T : class
    {
        var company = await CaptureActor.GetCustomerCompanyAsync(access, ct);
        if (company is null || !Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        if (http.Request.Query.TryGetValue("companyId", out var raw) && (raw.Count != 1 || !Guid.TryParse(raw[0], out var requested) || requested != company))
            return Results.Forbid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        if (!await ResidueReview.AuthorizeAsync(connection, transaction, actor, "residue.evidence.manage", company, ct) &&
            !await ResidueReview.AuthorizeAsync(connection, transaction, actor, "residue.evaluate", company, ct)) return Results.Forbid();
        var databaseNow = await db.Database.SqlQueryRaw<DateTimeOffset>(
            "SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        var items = await ResidueEvidenceReader.ReadPayloadsAsync<T>(connection, transaction, table, company.Value, databaseNow, ct);
        if (resourceId is not null)
            items = items.Where(x => x switch
            {
                ResidueSourceGroupVersion group => group.Id == resourceId,
                ResidueReportSelection selection => selection.Id == resourceId,
                _ => false
            }).ToList();
        if (resourceId is not null && items.Count == 0) return Results.NotFound();
        if (typeof(T) == typeof(ResidueReportSelection))
        {
            var selections = items.Cast<ResidueReportSelection>().ToArray();
            var responses = await SelectionResponsesAsync(db, company.Value, selections, ct);
            return resourceId is null ? Results.Ok(new { items = responses }) : Results.Ok(responses.Single());
        }
        return resourceId is null ? Results.Ok(new { items }) : Results.Ok(items.Single());
    }

    private static async Task<JsonObject[]> SelectionResponsesAsync(AppDbContext db, Guid companyId,
        IReadOnlyCollection<ResidueReportSelection> selections, CancellationToken ct)
    {
        var resultIds = selections.Select(x => x.SelectedResultId).Distinct().ToArray();
        var results = resultIds.Length == 0 ? [] : await (
            from result in db.LabResults.AsNoTracking()
            join set in db.LabResultSets on result.ResultSetId equals set.Id
            join association in db.LabConfirmedAssociations on set.Id equals association.ResultSetId
            join confirmation in db.LabReportConfirmations on association.ConfirmationId equals confirmation.Id
            join sample in db.Samples on association.SampleId equals sample.Id
            join substance in db.ActiveSubstances on result.SubstanceId equals (Guid?)substance.Id into substances
            from substance in substances.DefaultIfEmpty()
            where result.CompanyId == companyId && set.CompanyId == companyId &&
                association.CompanyId == companyId && confirmation.CompanyId == companyId && sample.CompanyId == companyId &&
                confirmation.ReportId == set.ReportId && confirmation.IdentityChecked && confirmation.TranscriptionChecked &&
                resultIds.Contains(result.Id)
            select new SelectedResultDetail(result.Id, sample.SourceLotId, result.SubstanceId,
                substance == null ? null : substance.Name, result.TestLabel, result.ResultKind,
                result.OriginalResultText, result.NumericValue, result.Unit)).Distinct().ToListAsync(ct);
        var byKey = results.ToDictionary(x => (x.Id, x.SourceId, x.SubstanceId));
        return selections.Select(selection =>
        {
            var response = JsonSerializer.SerializeToNode(selection, JsonSerializerOptions.Web)!.AsObject();
            byKey.TryGetValue((selection.SelectedResultId, selection.SourceId, selection.SubstanceId), out var result);
            response["selectedResult"] = result is null ? null : JsonSerializer.SerializeToNode(new
            {
                result.SubstanceName, result.TestLabel, result.ResultKind, result.OriginalResultText,
                result.NumericValue, result.Unit
            }, JsonSerializerOptions.Web);
            return response;
        }).ToArray();
    }

    private sealed record SelectedResultDetail(Guid Id, Guid SourceId, Guid? SubstanceId, string? SubstanceName,
        string TestLabel, string ResultKind, string OriginalResultText, string? NumericValue, string? Unit);

    private static async Task PublishAsync<T>(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string function, Guid actor, T item, CancellationToken ct)
    {
        if (function is not ("publish_residue_group" or "publish_residue_selection")) throw new ArgumentOutOfRangeException(nameof(function));
        await using var command = new NpgsqlCommand($"SELECT grainledger.capture_{function}($1,$2)", connection, transaction);
        command.Parameters.AddWithValue(actor); command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(item));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static Dictionary<string, string[]> Review(Guid id, DateTimeOffset from, DateTimeOffset? to,
        string evidence, string applicability, string reviewer, string authority, DateTimeOffset reviewed, DateTimeOffset now) =>
        ResidueReview.Validate(id, from, to, evidence, applicability, reviewer, authority, reviewed, now);
    private static IResult Invalid(string field, string message) => Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
    private static IResult Conflict(string title) => Results.Problem(statusCode: 409, title: title,
        extensions: new Dictionary<string, object?> { ["code"] = "RESIDUE_PUBLICATION_CONFLICT" });
}
