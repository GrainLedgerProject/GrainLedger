using System.Text.Json;
using GrainLedger.Api.Features.Catalogs;
using GrainLedger.Api.Features.Identity;
using GrainLedger.Api.Features.Ledger;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using GrainLedger.Api.Configuration;

namespace GrainLedger.Api.Features.Exports;

public sealed record ProposeBlendPlanRequest(Guid OperationId, Guid PreviewReference);

public static partial class ExportModule
{
    private static Task<bool> ProposalReadyAsync(AppDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('grainledger.exports_blend_plan_previews') IS NOT NULL AND
                   to_regclass('grainledger.exports_blend_plan_proposals') IS NOT NULL AS "Value"
            """).SingleAsync(ct);

    private static async Task<IResult> ProposeBlendPlanAsync(Guid id,
        ProposeBlendPlanRequest request, HttpContext http,
        ICurrentAccess access, AppDbContext db, LedgerService ledger,
        ResidueEvaluationService residue, ApplicableMrlRead applicableMrl,
        BlendAssessmentPolicyRead assessmentPolicies, TimeProvider clock,
        CancellationToken ct)
    {
        var scope = await ScopeAsync(http, db, access, Permissions.BlendPropose, ct);
        if (scope is null) return Results.Forbid();
        if (!await access.HasPermissionAsync(Permissions.ResidueEvaluate, ct)) return Results.Forbid();
        if (request.OperationId == Guid.Empty || request.PreviewReference == Guid.Empty)
            return Invalid(new() { ["request"] = ["Provide an operation ID and preview reference."] });
        if (!await http.RequestServices.GetRequiredService<ExportReadinessCache>()
                .CheckAsync("proposal", token => ProposalReadyAsync(db, token), ct))
            return Problem(503, "PROPOSAL_SCHEMA_NOT_READY", "Apply the reviewed Export proposal migration.");
        var hash = ExportRules.Hash("propose-blend-plan:" + id, request);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // The same global lock is acquired by Ledger stock/evidence writes and
        // Catalog MRL/assessment-policy publication. F13 writes acquire the
        // company lock below. Never invert this order in a proposal writer.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        await LockAsync(db, scope.Value.Company, ct);
        var prior = await db.Operations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.CompanyId == scope.Value.Company && x.ActorId == scope.Value.Actor &&
            x.OperationId == request.OperationId, ct);
        if (prior is not null)
        {
            var replay = Replay(prior, hash, http);
            if (prior.RequestHash == hash && prior.ResponseStatus == 201)
                http.Response.Headers.Location = $"/api/blend-plans/{id}/proposal";
            return replay;
        }
        var preview = await db.BlendPlanPreviews.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == request.PreviewReference && x.PlanId == id &&
            x.CompanyId == scope.Value.Company && x.ActorId == scope.Value.Actor, ct);
        if (preview is null) return Results.NotFound();
        if (preview.ExpiresAt <= clock.GetUtcNow())
            return Problem(409, "PLAN_PREVIEW_EXPIRED", "Run a new preview before proposing.");
        if (await db.BlendPlanProposals.AnyAsync(x => x.PlanId == id &&
            x.CompanyId == scope.Value.Company, ct))
            return Problem(409, "PLAN_ALREADY_PROPOSED", "This draft already has a proposal.");
        var previewRequest = JsonSerializer.Deserialize<PreviewBlendPlanRequest>(preview.RequestJson);
        var saved = ReadSavedBlendSelection(preview.SnapshotJson);
        if (previewRequest is null || saved is null)
            return Problem(409, "PLAN_PREVIEW_INVALID", "Run a new preview before proposing.");
        var recomputed = await ComputeBlendPlanPreviewAsync(id, previewRequest,
            http, access, db, ledger, residue, applicableMrl,
            assessmentPolicies, clock, false, Permissions.BlendPropose, ct, saved.Value.Selection);
        if (recomputed is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK } ||
            recomputed is not IValueHttpResult { Value: { } value }) return recomputed;
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(value,
            JsonDefaults.Web));
        var data = document.RootElement;
        if (data.GetProperty("outcome").GetString() != "PASS" ||
            data.GetProperty("assessmentStatus").GetString() != "PASS" ||
            data.GetProperty("dependencyRevision").GetString() != saved.Value.DependencyRevision)
            return Problem(409, "PLAN_PREVIEW_STALE", "Stock, demand, evidence or policy changed. Run a new preview.");
        var plan = await db.BlendPlanDrafts.AsNoTracking().SingleAsync(x => x.Id == id, ct);
        var now = clock.GetUtcNow();
        var proposal = new BlendPlanProposal
        {
            Id = Guid.NewGuid(), CompanyId = scope.Value.Company, PlanId = id,
            PreviewId = preview.Id, ActorId = scope.Value.Actor,
            SnapshotJson = preview.SnapshotJson, ProposedAt = now
        };
        db.BlendPlanProposals.Add(proposal);
        PlanEvent(db, plan, scope.Value.Actor, "PLAN_PROPOSED", now);
        var order = await db.Orders.SingleAsync(x => x.Id == plan.OrderId, ct);
        Event(db, order, scope.Value.Actor, "BLEND_PLAN_PROPOSED",
            new { planId = id, proposalId = proposal.Id, previewId = preview.Id }, now);
        await db.SaveChangesAsync(ct);
        var response = new { proposal.Id, planId = id, proposal.PreviewId,
            proposal.ProposedAt, assessment = await BlendAssessmentWithLocationNamesAsync(proposal.SnapshotJson, scope.Value.Company, db, ct),
            freshness = "NOT_RECHECKED", stockReserved = false };
        await StoreResultAsync(db, new ExportOperation
        {
            Id = Guid.NewGuid(), CompanyId = scope.Value.Company, ActorId = scope.Value.Actor,
            OperationId = request.OperationId, RequestHash = hash,
            OrderId = plan.OrderId, ContainerId = plan.ContainerId
        }, response, 201, plan.Version, ct);
        await transaction.CommitAsync(ct);
        http.Response.Headers.Location = $"/api/blend-plans/{id}/proposal";
        return Results.Created($"/api/blend-plans/{id}/proposal", response);
    }

    private static async Task<IResult> GetBlendPlanProposalAsync(Guid id,
        HttpContext http, ICurrentAccess access,
        AppDbContext db, LedgerService ledger, ResidueEvaluationService residue,
        ApplicableMrlRead applicableMrl, BlendAssessmentPolicyRead assessmentPolicies,
        TimeProvider clock, CancellationToken ct)
    {
        var scope = await ScopeAsync(http, db, access, Permissions.ExportOrdersRead, ct);
        if (scope is null) return Results.Forbid();
        if (!await http.RequestServices.GetRequiredService<ExportReadinessCache>()
                .CheckAsync("proposal", token => ProposalReadyAsync(db, token), ct))
            return Problem(503, "PROPOSAL_SCHEMA_NOT_READY", "Apply the reviewed Export proposal migration.");
        var proposal = await db.BlendPlanProposals.AsNoTracking().SingleOrDefaultAsync(x =>
            x.PlanId == id && x.CompanyId == scope.Value.Company, ct);
        if (proposal is null) return Results.NotFound();
        var plan = await db.BlendPlanDrafts.AsNoTracking().SingleAsync(x => x.Id == id, ct);
        var container = await db.Containers.AsNoTracking().SingleAsync(x => x.Id == plan.ContainerId, ct);
        var order = await db.Orders.AsNoTracking().SingleAsync(x => x.Id == plan.OrderId, ct);
        var storedPreview = await db.BlendPlanPreviews.AsNoTracking()
            .SingleAsync(x => x.Id == proposal.PreviewId && x.CompanyId == scope.Value.Company, ct);
        var assessment = await BlendAssessmentWithLocationNamesAsync(proposal.SnapshotJson, scope.Value.Company, db, ct);
        var residueFreshness = await ReadResidueFreshnessAsync(db, scope.Value.Actor, id, proposal.Id, ct);
        // F14 availability excludes reservations, including this plan's own.
        // The decision endpoint reports recorded reservation state; execution revalidates separately.
        try
        {
            var decision = await ReadBlendDecisionRowsAsync(db, id, scope.Value.Company, ct);
            if (decision.Count > 0 && decision[0].Status != "PENDING")
                return Results.Ok(new { proposal.Id, proposal.PlanId, proposal.PreviewId,
                    proposal.ProposedAt, assessment,
                    demandCurrent = DemandIsCurrent(plan, order, container),
                    stockAndEvidenceCurrent = (bool?)null,
                    residueFreshness,
                    freshness = residueFreshness?.GetProperty("freshness").GetString() ?? "NOT_RECHECKED",
                    freshnessReasons = residueFreshness?.GetProperty("freshness").GetString() is "STALE" or "REVIEW_REQUIRED"
                        ? new[] { "RESIDUE_REASSESSMENT_CHANGED" } : Array.Empty<string>(),
                    stockReserved = decision.Any(row => row.ReservedKg > row.ReleasedKg + row.ConsumedKg) });
        }
        catch (PostgresException ex) when (DecisionStorageUnavailable(ex)) { }

        var storedRequest = JsonSerializer.Deserialize<PreviewBlendPlanRequest>(storedPreview.RequestJson);
        var reasons = new List<string>();
        if (!DemandIsCurrent(plan, order, container)) reasons.Add("DEMAND_CHANGED");
        var storedSelection = ReadSavedBlendSelection(proposal.SnapshotJson);
        if (storedRequest is null || storedSelection is null) reasons.Add("PREVIEW_INVALID");
        if (storedRequest is not null && storedSelection is { } selected && reasons.Count == 0)
        {
            var current = await ComputeBlendPlanPreviewAsync(id, storedRequest,
                http, access, db, ledger, residue, applicableMrl,
                assessmentPolicies, clock, false, Permissions.ExportOrdersRead, ct, selected.Selection, recheckSavedSelection: true);
            if (current is not IStatusCodeHttpResult { StatusCode: StatusCodes.Status200OK } ||
                current is not IValueHttpResult { Value: { } value })
                reasons.Add("PLANNING_INPUTS_CHANGED_OR_UNAVAILABLE");
            else
            {
                using var document = JsonDocument.Parse(JsonSerializer.Serialize(value,
                    JsonDefaults.Web));
                var data = document.RootElement;
                if (data.GetProperty("outcome").GetString() != "PASS" ||
                    data.GetProperty("assessmentStatus").GetString() != "PASS" ||
                    data.GetProperty("dependencyRevision").GetString() != selected.DependencyRevision)
                    reasons.Add("PREVIEW_DEPENDENCIES_CHANGED");
            }
        }
        return Results.Ok(new { proposal.Id, proposal.PlanId, proposal.PreviewId,
            proposal.ProposedAt, assessment,
            demandCurrent = DemandIsCurrent(plan, order, container),
            residueFreshness,
            stockAndEvidenceCurrent = reasons.Count == 0,
            freshness = reasons.Count == 0 ? "CURRENT" : "STALE",
            freshnessReasons = reasons, stockReserved = false });
    }

    // This projection reports background compliance only; it cannot authorize execution.
    private static async Task<JsonElement?> ReadResidueFreshnessAsync(AppDbContext db, Guid actor, Guid plan,
        Guid proposal, CancellationToken ct)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var close = connection.State != System.Data.ConnectionState.Open;
        if (close) await connection.OpenAsync(ct);
        try
        {
            await using var ready = new NpgsqlCommand("SELECT to_regprocedure('grainledger.exports_residue_freshness_read(uuid,text,uuid,text)') IS NOT NULL", connection);
            if (await ready.ExecuteScalarAsync(ct) is not true) return null;
            await using var query = new NpgsqlCommand("SELECT grainledger.exports_residue_freshness_read($1,'PLAN',$2,$3)::text", connection);
            query.Parameters.AddWithValue(actor); query.Parameters.AddWithValue(plan); query.Parameters.AddWithValue(proposal.ToString());
            var raw = await query.ExecuteScalarAsync(ct);
            if (raw is not string text) return null;
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        finally { if (close) await connection.CloseAsync(); }
    }
}
