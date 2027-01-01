using System.Security.Claims;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GrainLedger.Api.Features.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace GrainLedger.Api.Features.Capture;

public sealed record FarmerCommand<T>(string DeviceId, Guid ClientOperationId, DateTimeOffset CapturedAt, T Payload, int ExpectedVersion = 0);
public sealed record FarmerInviteInput(Guid FarmerId, string? Email = null);
public sealed record FarmerAcceptInviteInput(string Token);
public sealed record FarmerAssignmentInput(Guid PlotSeasonId, DateOnly StartsOn, DateOnly EndsOn);
public sealed record FarmerReasonInput(string Reason);
public sealed record FarmerSubmissionInput(Guid AssignmentId, DateOnly AppliedOn, string? EvidenceRef, IReadOnlyList<SprayItemInput> Items,
    string? TreatedAreaHa = null, bool NoSpraysConfirmed = false);
public sealed record FarmerEmptyInput;
public sealed record FarmerReviewInput(string Action, string? Reason, Guid? ExistingDeclarationId = null);
public sealed record FarmerCorrectionInput(Guid SubmissionId, string Reason);
public sealed record FarmerSprayAmountCorrectionInput(int? ItemIndex, string? AppliedAmount, string? AppliedUnit);

public static class FarmerEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static IEndpointRouteBuilder MapFarmerEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>().WithTags("Farmer declarations");
        group.MapGet("/farmer-access/links", LinksAsync).RequireAuthorization("farmer-access.manage");
        group.MapGet("/farmer-access/invitations", InvitationsAsync).RequireAuthorization("farmer-access.manage");
        group.MapGet("/farmer-access/links/{id:guid}/assignments", LinkAssignmentsAsync).RequireAuthorization("farmer-access.manage");
        group.MapPost("/farmer-access/invitations", InviteAsync).RequireAuthorization("farmer-access.manage");
        group.MapPost("/farmer-access/invitations/accept", AcceptInviteAsync);
        group.MapPost("/farmer-access/invitations/{id:guid}/revoke", RevokeInviteAsync).RequireAuthorization("farmer-access.manage");
        group.MapPost("/farmer-access/links/{id:guid}/assignments", AssignAsync).RequireAuthorization("farmer-access.manage");
        group.MapPost("/farmer-access/links/{id:guid}/revoke", RevokeLinkAsync).RequireAuthorization("farmer-access.manage");
        group.MapPost("/farmer-access/assignments/{id:guid}/revoke", RevokeAssignmentAsync).RequireAuthorization("farmer-access.manage");
        group.MapGet("/farmer/me/assignments", AssignmentsAsync).RequireAuthorization("farmer.self.read");
        group.MapGet("/farmer/me/overview", FarmerOverviewEndpoints.GetAsync).RequireAuthorization("farmer.self.read");
        group.MapGet("/farmer/me/substances", SubstancesAsync).RequireAuthorization("farmer.self.read");
        group.MapGet("/farmer/me/plot-seasons/{id:guid}", PlotSeasonAsync).RequireAuthorization("farmer.self.read");
        group.MapGet("/farmer/me/spray-submissions", MySubmissionsAsync).RequireAuthorization("farmer.self.read");
        group.MapGet("/farmer/me/spray-submissions/{id:guid}", MySubmissionAsync).RequireAuthorization("farmer.self.read");
        group.MapPost("/farmer/me/spray-records", RecordSprayAsync).RequireAuthorization("farmer.submissions.write");
        group.MapPost("/farmer/me/spray-records/{id:guid}/amount-correction", CorrectSprayAmountAsync).RequireAuthorization("farmer.submissions.write");
        group.MapPost("/farmer/me/spray-records/{id:guid}/correction", CorrectRecordedSprayAsync).RequireAuthorization("farmer.submissions.write");
        group.MapPost("/farmer/me/spray-submissions/{id:guid}/record", RecordExistingAsync).RequireAuthorization("farmer.submissions.write");
        group.MapPost("/farmer/me/spray-submissions", CreateSubmissionAsync).RequireAuthorization("farmer.submissions.write");
        group.MapPut("/farmer/me/spray-submissions/{id:guid}", UpdateSubmissionAsync).RequireAuthorization("farmer.submissions.write");
        group.MapPost("/farmer/me/spray-submissions/{id:guid}/submit", SubmitAsync).RequireAuthorization("farmer.submissions.write");
        group.MapPost("/farmer/me/spray-submissions/{id:guid}/withdraw", WithdrawAsync).RequireAuthorization("farmer.submissions.write");
        group.MapGet("/farmer/me/spray-correction-requests", MyCorrectionsAsync).RequireAuthorization("farmer.self.read");
        group.MapPost("/farmer/me/spray-correction-requests", CorrectionAsync).RequireAuthorization("farmer.submissions.write");
        group.MapGet("/farmer-spray-reviews", ReviewsAsync).RequireAuthorization("farmer-submissions.review");
        group.MapGet("/farmer-spray-reviews/{id:guid}", ReviewDetailAsync).RequireAuthorization("farmer-submissions.review");
        group.MapPost("/farmer-spray-reviews/{id:guid}/decisions", ReviewAsync).RequireAuthorization("farmer-submissions.review");
        endpoints.MapCaptureWorkItemEndpoints();
        return endpoints;
    }

    private sealed record Actor(Guid Id, Guid? CompanyId, string? Role, string Email);
    private static Task<Actor?> ActorAsync(ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
        db.Users.AsNoTracking().Where(x => x.Id == principal.RequiredUserId() && x.IsActive)
            .Select(x => new Actor(x.Id, x.OrganizationId, x.Role, x.Email)).SingleOrDefaultAsync(ct);
    private static bool Staff(Actor? actor) => actor is { Role: Roles.PurchasingStaff, CompanyId: not null };
    private static bool Farmer(Actor? actor) => actor is { Role: Roles.Farmer, CompanyId: null };
    private static IResult Problem(int status, string code, string title) => Results.Problem(statusCode: status, title: title,
        extensions: new Dictionary<string, object?> { ["code"] = code });
    private sealed class Rejected(int status, string code, string title) : Exception(title)
    { public int Status { get; } = status; public string Code { get; } = code; }
    private static void Require(bool value, int status, string code, string title) { if (!value) throw new Rejected(status, code, title); }
    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool InvalidEnvelope<T>(FarmerCommand<T> req, TimeProvider clock) =>
        req.ClientOperationId == Guid.Empty || string.IsNullOrWhiteSpace(req.DeviceId) || req.DeviceId.Trim().Length > 100 ||
        req.CapturedAt == default || req.CapturedAt > clock.GetUtcNow().AddMinutes(5) || req.Payload is null;

    private static IResult ReplayPriorOperation(CaptureOperation prior, Actor actor, string hash)
    {
        if (prior.SubmittedBy != actor.Id) return Results.Forbid();
        if (prior.PayloadHash != hash) return Problem(409, "OPERATION_CONFLICT", "The operation ID was used with different content.");
        return prior.Status == "APPLIED" && prior.ResultPayload is not null
            ? Results.Ok(JsonSerializer.Deserialize<JsonElement>(prior.ResultPayload))
            : Problem(409, "OPERATION_NOT_APPLIED", "The operation has no accepted result.");
    }

    // Caller selects company only through a scoped persisted object, never from a Farmer request field.
    private static async Task<IResult> WriteAsync<T>(Guid company, string operation, FarmerCommand<T> req,
        Actor actor, AppDbContext db, TimeProvider clock, Func<DateTimeOffset, Task<object>> mutation, CancellationToken ct)
    {
        if (InvalidEnvelope(req, clock))
            return Problem(400, "FARMER_REQUEST_INVALID", "Operation ID, device, capture time and payload are required.");
        var canonical = JsonSerializer.Serialize(new { operation, actor.Id, req.CapturedAt, req.ExpectedVersion, req.Payload }, Json);
        var hash = Hash(canonical); var device = req.DeviceId.Trim();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var current = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == actor.Id && x.IsActive, ct);
        if (current is null || current.Role != actor.Role || current.OrganizationId != actor.CompanyId) return Results.Forbid();
        var prior = await db.OfflineOperations.AsNoTracking().SingleOrDefaultAsync(x => x.CompanyId == company && x.DeviceId == device && x.ClientOperationId == req.ClientOperationId, ct);
        if (prior is not null) return ReplayPriorOperation(prior, actor, hash);
        try
        {
            var now = clock.GetUtcNow(); var result = await mutation(now);
            var storedResult = JsonSerializer.SerializeToNode(result, Json)!;
            var resultJson = storedResult.ToJsonString(Json);
            var e = new CaptureBusinessEvent { Id = Guid.NewGuid(), CompanyId = company, ActorId = actor.Id,
                EventType = operation.Split(':', 2)[0], OccurredAt = req.CapturedAt.ToUniversalTime(), RecordedAt = now,
                CorrelationId = req.ClientOperationId, Payload = JsonSerializer.Serialize(new { schemaVersion = 1, result = storedResult }, Json) };
            db.BusinessEvents.Add(e);
            db.OfflineOperations.Add(new CaptureOperation { CompanyId = company, SubmittedBy = actor.Id, DeviceId = device,
                ClientOperationId = req.ClientOperationId, CapturedAt = req.CapturedAt.ToUniversalTime(), ReceivedAt = now,
                PayloadHash = hash, Payload = req.Payload is FarmerAcceptInviteInput acceptSecret
                    ? JsonSerializer.Serialize(new { operation, actor.Id, req.CapturedAt, tokenHash = Hash(acceptSecret.Token) }, Json) : canonical,
                Status = "APPLIED", AppliedEventId = e.Id,
                ResultPayload = resultJson });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct); return Results.Ok(result);
        }
        catch (Rejected ex) { return Problem(ex.Status, ex.Code, ex.Message); }
        catch (DbUpdateConcurrencyException) { return Problem(412, "FARMER_RECORD_STALE", "Reload the record before changing it."); }
    }

    private static async Task<IResult> LinksAsync(Guid? farmerId, ClaimsPrincipal p, AppDbContext db, CancellationToken ct)
    {
        var actor = await ActorAsync(p, db, ct); if (!Staff(actor)) return Results.Forbid();
        var rows = await (from l in db.Set<FarmerAccessLink>().AsNoTracking()
            join f in db.Farmers on l.FarmerId equals f.Id
            join u in db.Users on l.UserId equals u.Id
            where l.CompanyId == actor!.CompanyId && f.CompanyId == l.CompanyId && (!farmerId.HasValue || l.FarmerId == farmerId.Value)
            orderby l.GrantedAt descending
            select new { l.Id, l.CompanyId, l.FarmerId, FarmerName = f.Name, FarmerCode = f.Code,
                l.UserId, u.Email, l.Status, l.Version }).Take(100).ToArrayAsync(ct);
        return Results.Ok(new { items = rows });
    }
    private static async Task<IResult> InviteAsync(FarmerCommand<FarmerInviteInput> req, ClaimsPrincipal p, AppDbContext db, TimeProvider clock,
        IEmailSender emailSender, IConfiguration configuration, CancellationToken ct)
    {
        var a = await ActorAsync(p, db, ct); if (!Staff(a)) return Results.Forbid();
        if (!emailSender.IsConfigured) return Problem(503, "EMAIL_NOT_CONFIGURED", "Invitation email is not configured.");
        var configuredWebBaseUrl = configuration["FarmerInvitations:WebBaseUrl"];
        var webBaseUrl = !string.IsNullOrWhiteSpace(configuredWebBaseUrl)
            ? configuredWebBaseUrl
            : configuration.GetSection("Cors:AllowedOrigins").Get<string[]>()?.FirstOrDefault();
        if (!Uri.TryCreate(webBaseUrl, UriKind.Absolute, out var webUri) || webUri.Scheme is not ("http" or "https") ||
            webUri.UserInfo.Length > 0 || webUri.Query.Length > 0 || webUri.Fragment.Length > 0)
            return Problem(503, "INVITATION_URL_NOT_CONFIGURED", "Farmer invitation web URL is not configured.");
        if (InvalidEnvelope(req, clock))
            return Problem(400, "FARMER_REQUEST_INVALID", "Operation ID, device, capture time and payload are required.");

        var company = a!.CompanyId!.Value;
        var device = req.DeviceId.Trim();
        var canonical = JsonSerializer.Serialize(new { operation = "FARMER_INVITED", a.Id, req.CapturedAt, req.ExpectedVersion, req.Payload }, Json);
        var hash = Hash(canonical);
        var prior = await db.OfflineOperations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.CompanyId == company && x.DeviceId == device && x.ClientOperationId == req.ClientOperationId, ct);
        if (prior is not null) return ReplayPriorOperation(prior, a, hash);

        if (req.Payload.FarmerId == Guid.Empty)
            return Problem(400, "INVITATION_INVALID", "A farmer is required.");
        var previewFarmer = await db.Farmers.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == req.Payload.FarmerId && x.CompanyId == company, ct);
        if (previewFarmer is null)
            return Problem(404, "FARMER_NOT_FOUND", "Farmer not found.");
        var previewEmail = Clean(previewFarmer.Email ?? req.Payload.Email);
        if (previewEmail is not { Length: <= 320 } || !System.Net.Mail.MailAddress.TryCreate(previewEmail, out _) ||
            (previewFarmer.Email is not null && req.Payload.Email is not null &&
             !string.Equals(previewEmail, req.Payload.Email.Trim(), StringComparison.OrdinalIgnoreCase)))
            return Problem(400, "INVITATION_INVALID", "Save the farmer's email before inviting; it must match the recorded address.");

        var normalizedEmail = previewEmail.ToLowerInvariant();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var tokenHash = Hash(token);
        var invitation = Uri.EscapeDataString(JsonSerializer.Serialize(new { token, email = normalizedEmail, name = previewFarmer.Name }, Json));
        var invitationUrl = $"{webBaseUrl!.TrimEnd('/')}/#farmer-invite={invitation}";

        // Send SMTP outside any DB transaction or advisory lock so slow mail never stalls stock/capture writes.
        await emailSender.SendFarmerInvitationAsync(normalizedEmail, previewFarmer.Name, invitationUrl, ct);

        return await WriteAsync(company, "FARMER_INVITED", req, a, db, clock, async now =>
        {
            Require(req.Payload.FarmerId != Guid.Empty, 400, "INVITATION_INVALID", "A farmer is required.");
            var farmer = await db.Farmers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == req.Payload.FarmerId && x.CompanyId == company, ct);
            Require(farmer is not null, 404, "FARMER_NOT_FOUND", "Farmer not found.");
            var email = Clean(farmer!.Email ?? req.Payload.Email);
            Require(email is { Length: <= 320 } && System.Net.Mail.MailAddress.TryCreate(email, out _) &&
                (farmer.Email is null || req.Payload.Email is null || string.Equals(email, req.Payload.Email.Trim(), StringComparison.OrdinalIgnoreCase)),
                400, "INVITATION_INVALID", "Save the farmer's email before inviting; it must match the recorded address.");
            Require(string.Equals(email!.ToLowerInvariant(), normalizedEmail, StringComparison.Ordinal),
                409, "INVITATION_EMAIL_CHANGED", "The farmer's email changed while sending the invitation. Retry to send to the updated address.");
            var invite = new FarmerAccessInvitation { Id = Guid.NewGuid(), CompanyId = company,
                FarmerId = req.Payload.FarmerId, Email = normalizedEmail, TokenHash = tokenHash,
                InvitedBy = a.Id, CreatedAt = now, ExpiresAt = now.AddDays(7) };
            db.Add(invite);
            return new { invite.Id, invite.CompanyId, invite.FarmerId, invite.Email, invite.ExpiresAt, emailSent = true };
        }, ct);
    }
    private static async Task<IResult> InvitationsAsync(Guid? farmerId,ClaimsPrincipal p,AppDbContext db,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Staff(a))return Results.Forbid();
        var rows=await db.Set<FarmerAccessInvitation>().AsNoTracking().Where(x=>x.CompanyId==a!.CompanyId && (!farmerId.HasValue || x.FarmerId==farmerId.Value)).OrderByDescending(x=>x.CreatedAt)
            .Select(x=>new{x.Id,x.CompanyId,x.FarmerId,x.Email,x.Status,x.ExpiresAt,x.CreatedAt,x.AcceptedBy,x.LinkId}).Take(100).ToArrayAsync(ct);
        return Results.Ok(new{items=rows});
    }
    private static async Task<IResult> LinkAssignmentsAsync(Guid id,ClaimsPrincipal p,AppDbContext db,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Staff(a))return Results.Forbid();
        if(!await db.Set<FarmerAccessLink>().AnyAsync(x=>x.Id==id&&x.CompanyId==a!.CompanyId,ct))return Problem(404,"FARMER_LINK_NOT_FOUND","Access link not found.");
        var rows=await db.Set<FarmerPlotSeasonAssignment>().AsNoTracking().Where(x=>x.AccessLinkId==id&&x.CompanyId==a!.CompanyId).OrderByDescending(x=>x.AssignedAt).Take(100).ToArrayAsync(ct);
        return Results.Ok(new{items=rows});
    }
    private static async Task<IResult> AcceptInviteAsync(FarmerCommand<FarmerAcceptInviteInput> req, ClaimsPrincipal p, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var a = await ActorAsync(p, db, ct); if (a is null || a.CompanyId is not null || a.Role is not (null or Roles.Farmer)) return Results.Forbid();
        var hash = Hash(req.Payload?.Token ?? "");
        var invite = await db.Set<FarmerAccessInvitation>().SingleOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (invite is null) return Problem(404, "INVITATION_NOT_FOUND", "Invitation not found.");
        return await WriteAsync(invite.CompanyId, "FARMER_INVITATION_ACCEPTED", req, a, db, clock, async now =>
        {
            await db.Entry(invite).ReloadAsync(ct);
            Require(invite.Status == "PENDING" && invite.ExpiresAt > now, 409, "INVITATION_NOT_AVAILABLE", "The invitation was used, revoked or expired.");
            Require(string.Equals(invite.Email, a.Email.Trim(), StringComparison.OrdinalIgnoreCase), 403, "INVITATION_IDENTITY_MISMATCH", "Sign in as the invited account.");
            var user = await db.Users.SingleAsync(x => x.Id == a.Id && x.IsActive, ct);
            Require(user.OrganizationId is null && user.Role is null or Roles.Farmer, 403, "FARMER_ACCOUNT_REQUIRED", "An unassigned or Farmer account is required.");
            var link = await db.Set<FarmerAccessLink>().SingleOrDefaultAsync(x => x.UserId == a.Id && x.CompanyId == invite.CompanyId && x.FarmerId == invite.FarmerId, ct);
            if (link is null) { link = new FarmerAccessLink { Id = Guid.NewGuid(), UserId = a.Id, CompanyId = invite.CompanyId, FarmerId = invite.FarmerId, GrantedAt = now, GrantedBy = invite.InvitedBy }; db.Add(link); }
            else { link.Status = "ACTIVE"; link.Version++; }
            // Flush the new link before an invitation references it; the surrounding transaction stays atomic.
            await db.SaveChangesAsync(ct);
            user.Role = Roles.Farmer; user.Version = Guid.NewGuid(); user.UpdatedAt = now;
            invite.Status = "ACCEPTED"; invite.AcceptedBy = a.Id; invite.LinkId = link.Id;
            await FarmerAssignmentSync.AddForLinkAsync(db, link, invite.InvitedBy, now, ct);
            return new { id = link.Id, link.CompanyId, link.FarmerId, link.Status, link.Version, role = Roles.Farmer };
        }, ct);
    }
    private static async Task<IResult> AssignAsync(Guid id, FarmerCommand<FarmerAssignmentInput> req, ClaimsPrincipal p, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var a = await ActorAsync(p, db, ct); if (!Staff(a)) return Results.Forbid();
        return await WriteAsync(a!.CompanyId!.Value, "FARMER_PLOT_SEASON_ASSIGNED", req, a, db, clock, async now =>
        {
            var l = await db.Set<FarmerAccessLink>().SingleOrDefaultAsync(x => x.Id == id && x.CompanyId == a.CompanyId, ct);
            Require(l is not null && l.Status == "ACTIVE", 404, "FARMER_LINK_NOT_AVAILABLE", "An active access link is required.");
            Require(req.Payload.StartsOn != default && req.Payload.EndsOn >= req.Payload.StartsOn, 400, "ASSIGNMENT_DATES_INVALID", "Assignment dates are invalid.");
            var source = await (from ps in db.PlotSeasons join plot in db.Plots on ps.PlotId equals plot.Id
                join season in db.CropSeasons on ps.SeasonId equals season.Id
                where ps.Id == req.Payload.PlotSeasonId && ps.CompanyId == a.CompanyId && plot.CompanyId == ps.CompanyId && plot.FarmerId == l!.FarmerId
                    && season.CompanyId==ps.CompanyId && req.Payload.StartsOn>=season.StartsOn && req.Payload.EndsOn<=season.EndsOn
                select ps.Id).AnyAsync(ct);
            Require(source, 404, "PLOT_SEASON_NOT_AVAILABLE", "The plot-season must belong to the linked farmer and assignment dates must fit the crop season.");
            Require(!await db.Set<FarmerPlotSeasonAssignment>().AnyAsync(x => x.AccessLinkId == id && x.PlotSeasonId == req.Payload.PlotSeasonId && x.Status == "ACTIVE", ct),409,"ASSIGNMENT_EXISTS","An active assignment already exists.");
            var row = new FarmerPlotSeasonAssignment { Id = Guid.NewGuid(), CompanyId = a.CompanyId.Value, AccessLinkId = id, PlotSeasonId = req.Payload.PlotSeasonId,
                StartsOn = req.Payload.StartsOn, EndsOn = req.Payload.EndsOn, AssignedBy = a.Id, AssignedAt = now };
            db.Add(row); return row;
        }, ct);
    }
    private static async Task<IResult> RevokeInviteAsync(Guid id, FarmerCommand<FarmerReasonInput> req, ClaimsPrincipal p, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Staff(a))return Results.Forbid();
        return await WriteAsync(a!.CompanyId!.Value,"FARMER_INVITATION_REVOKED:"+id,req,a,db,clock,async now=>
        {
            var row=await db.Set<FarmerAccessInvitation>().SingleOrDefaultAsync(x=>x.Id==id&&x.CompanyId==a.CompanyId,ct);
            Require(row is not null,404,"INVITATION_NOT_FOUND","Invitation not found.");
            Require(row!.Status=="PENDING",409,"INVITATION_NOT_AVAILABLE","Only a pending invitation can be revoked.");Reason(req.Payload.Reason);
            row.Status="REVOKED";return new{row.Id,row.Status};
        },ct);
    }
    private static async Task<IResult> SubstancesAsync(ClaimsPrincipal p, AppDbContext db,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Farmer(a))return Results.Forbid();
        return Results.Ok(new{items=await db.ActiveSubstances.AsNoTracking().OrderBy(x=>x.Code).Select(x=>new{x.Id,x.Code,x.Name}).Take(500).ToArrayAsync(ct)});
    }
    private static async Task<IResult> RevokeLinkAsync(Guid id, FarmerCommand<FarmerReasonInput> req, ClaimsPrincipal p, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var a = await ActorAsync(p, db, ct); if (!Staff(a)) return Results.Forbid();
        return await WriteAsync(a!.CompanyId!.Value,"FARMER_ACCESS_REVOKED",req,a,db,clock,async now =>
        {
            var row = await db.Set<FarmerAccessLink>().SingleOrDefaultAsync(x => x.Id == id && x.CompanyId == a.CompanyId, ct);
            Require(row is not null,404,"FARMER_LINK_NOT_FOUND","Access link not found."); Version(row!.Version,req.ExpectedVersion); Reason(req.Payload.Reason);
            row.Status="REVOKED"; row.Version++;
            var assignments=await db.Set<FarmerPlotSeasonAssignment>().Where(x=>x.AccessLinkId==id&&x.CompanyId==a.CompanyId&&x.Status=="ACTIVE").ToArrayAsync(ct);
            foreach(var assignment in assignments){assignment.Status="REVOKED";assignment.Version++;}
            return new {row.Id,row.Status,row.Version,revokedAssignmentIds=assignments.Select(x=>x.Id).ToArray()};
        },ct);
    }
    private static async Task<IResult> RevokeAssignmentAsync(Guid id, FarmerCommand<FarmerReasonInput> req, ClaimsPrincipal p, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var a = await ActorAsync(p, db, ct); if (!Staff(a)) return Results.Forbid();
        return await WriteAsync(a!.CompanyId!.Value,"FARMER_ASSIGNMENT_REVOKED",req,a,db,clock,async now =>
        {
            var row=await db.Set<FarmerPlotSeasonAssignment>().SingleOrDefaultAsync(x=>x.Id==id && x.CompanyId==a.CompanyId,ct);
            Require(row is not null,404,"ASSIGNMENT_NOT_FOUND","Assignment not found.");Version(row!.Version,req.ExpectedVersion);Reason(req.Payload.Reason);
            row.Status="REVOKED";row.Version++;return new {row.Id,row.Status,row.Version};
        },ct);
    }
    private static IQueryable<FarmerPlotSeasonAssignment> ActiveAssignments(AppDbContext db, Guid user, DateOnly today) =>
        from assignment in db.Set<FarmerPlotSeasonAssignment>() join link in db.Set<FarmerAccessLink>() on assignment.AccessLinkId equals link.Id
        join ps in db.PlotSeasons on assignment.PlotSeasonId equals ps.Id
        join plot in db.Plots on ps.PlotId equals plot.Id
        join farmer in db.Farmers on link.FarmerId equals farmer.Id
        where link.UserId==user && link.Status=="ACTIVE" && assignment.Status=="ACTIVE" && link.CompanyId==assignment.CompanyId && assignment.StartsOn<=today && today<=assignment.EndsOn
            && ps.CompanyId==assignment.CompanyId && plot.CompanyId==ps.CompanyId && plot.FarmerId==farmer.Id && farmer.CompanyId==link.CompanyId
        select assignment;
    private static DateOnly Today(TimeProvider clock)=>DateOnly.FromDateTime(clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).DateTime);
    private static async Task<IResult> AssignmentsAsync(ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Farmer(a))return Results.Forbid();
        var rows=await (from x in ActiveAssignments(db,a!.Id,Today(clock)) join ps in db.PlotSeasons on x.PlotSeasonId equals ps.Id
            join plot in db.Plots on ps.PlotId equals plot.Id join season in db.CropSeasons on ps.SeasonId equals season.Id
            join company in db.Organizations on x.CompanyId equals company.Id
            orderby company.Name,plot.Code select new {x.Id,x.CompanyId,CompanyName=company.Name,x.PlotSeasonId,plot.Code,season.Name,ps.RiceVariety,
                ps.TargetMarketId,TargetMarketName=db.Markets.Where(m=>m.Id==ps.TargetMarketId).Select(m=>m.Name).FirstOrDefault(),ps.CommitmentNote,
                x.StartsOn,x.EndsOn,x.Version}).Take(100).ToArrayAsync(ct);
        return Results.Ok(new {items=rows});
    }
    private static async Task<IResult> PlotSeasonAsync(Guid id,ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Farmer(a))return Results.Forbid();
        var row=await (from x in ActiveAssignments(db,a!.Id,Today(clock)) join ps in db.PlotSeasons on x.PlotSeasonId equals ps.Id
            join plot in db.Plots on ps.PlotId equals plot.Id join season in db.CropSeasons on ps.SeasonId equals season.Id
            where ps.Id==id select new {assignmentId=x.Id,x.CompanyId,ps.Id,ps.PlotId,PlotCode=plot.Code,ps.SeasonId,SeasonName=season.Name,ps.RiceVariety,
                ps.TargetMarketId,TargetMarketName=db.Markets.Where(m=>m.Id==ps.TargetMarketId).Select(m=>m.Name).FirstOrDefault(),ps.CommitmentNote,
                x.StartsOn,x.EndsOn}).SingleOrDefaultAsync(ct);
        return row is null?Problem(404,"ASSIGNMENT_NOT_FOUND","Assigned plot-season not found."):Results.Ok(row);
    }
    private static IQueryable<FarmerSpraySubmission> OwnSubmissions(AppDbContext db,Guid user)=>
        from s in db.Set<FarmerSpraySubmission>() join a in db.Set<FarmerPlotSeasonAssignment>() on s.AssignmentId equals a.Id
        join l in db.Set<FarmerAccessLink>() on a.AccessLinkId equals l.Id
        where s.FarmerUserId==user && l.UserId==user && l.Status=="ACTIVE" && a.Status=="ACTIVE" select s;
    private static async Task<IResult> MySubmissionsAsync(int? page,int? pageSize,ClaimsPrincipal p,AppDbContext db,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Farmer(a))return Results.Forbid();
        var pg=page??1;var size=pageSize??25;if(pg<1||size<1||size>100||pg>100000)return Problem(400,"PAGINATION_INVALID","Invalid pagination.");
        var q=OwnSubmissions(db,a!.Id).AsNoTracking();var rows=await q.OrderByDescending(x=>x.UpdatedAt).ThenBy(x=>x.Id).Skip((pg-1)*size).Take(size+1).ToArrayAsync(ct);
        return Results.Ok(new {items=rows.Take(size),page=pg,pageSize=size,hasMore=rows.Length>size});
    }
    private static async Task<IResult> MySubmissionAsync(Guid id,ClaimsPrincipal p,AppDbContext db,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Farmer(a))return Results.Forbid();
        var row=await OwnSubmissions(db,a!.Id).AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        if(row is null)return Problem(404,"SUBMISSION_NOT_FOUND","Submission not found.");
        var reviews=await db.Set<FarmerSprayReviewEvent>().AsNoTracking().Where(x=>x.SubmissionId==id).OrderBy(x=>x.RecordedAt).ToArrayAsync(ct);
        var revisions=await db.Set<FarmerSprayRevision>().AsNoTracking().Where(x=>x.SubmissionId==id).OrderBy(x=>x.RevisionNo).ToArrayAsync(ct);
        return Results.Ok(new {submission=row,reviews,revisions});
    }
    private static async Task<FarmerPlotSeasonAssignment?> AssignmentAsync(Guid id,Guid user,AppDbContext db,TimeProvider clock,CancellationToken ct)=>await ActiveAssignments(db,user,Today(clock)).SingleOrDefaultAsync(x=>x.Id==id,ct);
    private static async Task ValidateInput(FarmerSubmissionInput payload,FarmerPlotSeasonAssignment assignment,AppDbContext db,TimeProvider clock,CancellationToken ct)
    {
        Require(payload.AppliedOn!=default && payload.AppliedOn<=Today(clock) && payload.AppliedOn>=assignment.StartsOn && payload.AppliedOn<=assignment.EndsOn,400,"APPLICATION_DATE_INVALID","Declaration date must be within the assignment and not in the future.");
        Require(Clean(payload.EvidenceRef)?.Length is not >500,400,"EVIDENCE_REF_INVALID","Evidence reference is too long.");
        if(payload.NoSpraysConfirmed)
        {
            Require(payload.Items is {Count:0} && payload.TreatedAreaHa is null,400,"NO_SPRAY_CONFLICT","A no-spray declaration cannot include applied products or treated area.");
            return;
        }
        Require(payload.Items is {Count:>0 and <=50},400,"SPRAY_ITEMS_REQUIRED","Provide 1 to 50 spray items.");
        Require(payload.TreatedAreaHa is null || Positive(payload.TreatedAreaHa,4,99999999m),400,"TREATED_AREA_INVALID","Treated area must be a positive number of hectares with at most 4 decimal places.");
        foreach(var item in payload.Items!)
        {
            Require(item is not null && (Clean(item.ProductName) is not null || item.SubstanceId is not null) && item.SubstanceId!=Guid.Empty && Clean(item.ProductName)?.Length is not >300,400,"SPRAY_ITEM_INVALID","Provide a product or known substance for each item.");
            if (item is null) continue; // Require above throws; keep nullable flow analysis explicit.
            Require(Pair(item.AppliedAmount,item.AppliedUnit,["L","ML","KG","G"]),400,"SPRAY_AMOUNT_INVALID","Provide a positive product amount and its unit together.");
            Require(item.AppliedAmount is null || payload.TreatedAreaHa is not null,400,"TREATED_AREA_REQUIRED","Treated area is required when product amount is supplied.");
            Require(Pair(item.LabelConcentration,item.LabelConcentrationUnit,["G/L","G/KG","MG/L","MG/KG","%"]),400,"LABEL_CONCENTRATION_INVALID","Provide a positive label concentration and its unit together.");
            Require(item.LabelConcentration is null || item.SubstanceId is not null,400,"SUBSTANCE_REQUIRED","Identify the active substance when recording its label concentration.");
            Require(item.LabelConcentrationUnit != "%" || !decimal.TryParse(item.LabelConcentration,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var percent) || percent<=100,400,"LABEL_CONCENTRATION_INVALID","A percentage cannot exceed 100.");
            if (item.Ingredients is not null)
            {
                Require(Clean(item.ProductName) is not null && item.SubstanceId is null && item.LabelConcentration is null && item.LabelConcentrationUnit is null &&
                    item.Ingredients.Count is > 0 and <= 20 && item.Ingredients.All(i => i is not null && i.SubstanceId != Guid.Empty) &&
                    item.Ingredients.Select(i => i.SubstanceId).Distinct().Count() == item.Ingredients.Count,
                    400,"SPRAY_INGREDIENTS_INVALID","Provide a named product and 1 to 20 distinct active substances.");
                foreach (var ingredient in item.Ingredients)
                {
                    Require(Pair(ingredient.LabelConcentration,ingredient.LabelConcentrationUnit,["G/L","G/KG","MG/L","MG/KG","%"]),
                        400,"LABEL_CONCENTRATION_INVALID","Each active substance needs a valid label concentration and unit when supplied.");
                    Require(ingredient.LabelConcentrationUnit != "%" || !decimal.TryParse(ingredient.LabelConcentration,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var ingredientPercent) || ingredientPercent<=100,
                        400,"LABEL_CONCENTRATION_INVALID","A percentage cannot exceed 100.");
                }
            }
        }
        var ids=payload.Items.SelectMany(x=>x.Ingredients is null
            ? x.SubstanceId.HasValue ? [x.SubstanceId.Value] : Array.Empty<Guid>()
            : x.Ingredients.Select(i=>i.SubstanceId)).Distinct().ToArray();
        Require(await db.ActiveSubstances.CountAsync(x=>ids.Contains(x.Id),ct)==ids.Length,400,"SUBSTANCE_NOT_FOUND","A substance is not available in the catalog.");
    }
    private static bool Positive(string? value,int scale,decimal maximum)=>
        value is not null && decimal.TryParse(value,NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var number) &&
        number>0 && number<=maximum && decimal.Round(number,scale)==number;
    private static bool Pair(string? value,string? unit,string[] units)=>
        value is null && string.IsNullOrWhiteSpace(unit) || Positive(value,12,999999999999m) && units.Contains(Clean(unit)?.ToUpperInvariant());
    private static async Task<IResult> RecordSprayAsync(FarmerCommand<FarmerSubmissionInput> req,ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct)
    {
        var actor=await ActorAsync(p,db,ct);if(!Farmer(actor))return Results.Forbid();
        if(req.Payload is null)return Problem(400,"FARMER_REQUEST_INVALID","Payload is required.");
        var assignment=await AssignmentAsync(req.Payload.AssignmentId,actor!.Id,db,clock,ct);
        if(assignment is null)return Problem(404,"ASSIGNMENT_NOT_FOUND","Active assignment not found.");
        return await WriteAsync(assignment.CompanyId,"FARMER_SPRAY_RECORDED",req,actor,db,clock,async now=>
        {
            var current=await AssignmentAsync(req.Payload.AssignmentId,actor.Id,db,clock,ct);
            Require(current is not null,403,"ASSIGNMENT_NOT_AVAILABLE","Assignment is no longer active.");
            await ValidateInput(req.Payload,current!,db,clock,ct);
            await CheckRecordingConflict(req.Payload,current!,db,ct);
            var submission=new FarmerSpraySubmission{Id=Guid.NewGuid(),CompanyId=current!.CompanyId,
                AssignmentId=current.Id,FarmerUserId=actor.Id,Status="RECORDED",Payload=JsonSerializer.Serialize(req.Payload,Json),
                CreatedAt=now,UpdatedAt=now};
            submission.OfficialDeclarationId=await CreateOfficialSprayAsync(req.Payload,submission,current,actor.Id,req.ClientOperationId,now,db,ct);
            db.Add(submission);
            // The revision has a composite FK to this submission. Persist its parent first;
            // WriteAsync keeps both saves in the same transaction.
            await db.SaveChangesAsync(ct);
            db.Add(new FarmerSprayRevision{SubmissionId=submission.Id,RevisionNo=1,CompanyId=submission.CompanyId,
                Payload=submission.Payload,RecordedBy=actor.Id,RecordedAt=now});
            return submission;
        },ct);
    }
    private static async Task<IResult> RecordExistingAsync(Guid id,FarmerCommand<FarmerEmptyInput> req,ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct)
    {
        var actor=await ActorAsync(p,db,ct);if(!Farmer(actor))return Results.Forbid();
        var prior=await OwnSubmissions(db,actor!.Id).AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        if(prior is null)return Problem(404,"SUBMISSION_NOT_FOUND","Submission not found.");
        return await WriteAsync(prior.CompanyId,"FARMER_SPRAY_RECORDED:"+id,req,actor,db,clock,async now=>
        {
            var submission=await OwnedEditable(id,actor.Id,req.ExpectedVersion,db,clock,ct);
            Require(submission.Status is "DRAFT" or "NEEDS_INFORMATION" or "SUBMITTED",409,"SUBMISSION_STATE_INVALID","Only an unrecorded declaration can be recorded.");
            var assignment=await AssignmentAsync(submission.AssignmentId,actor.Id,db,clock,ct);
            var input=JsonSerializer.Deserialize<FarmerSubmissionInput>(submission.Payload,Json)!;
            await ValidateInput(input,assignment!,db,clock,ct);
            await CheckRecordingConflict(input,assignment!,db,ct);
            submission.OfficialDeclarationId=await CreateOfficialSprayAsync(input,submission,assignment!,actor.Id,req.ClientOperationId,now,db,ct);
            submission.Status="RECORDED";submission.Version++;submission.UpdatedAt=now;
            if(!await db.Set<FarmerSprayRevision>().AnyAsync(x=>x.SubmissionId==submission.Id&&x.RevisionNo==submission.RevisionNo,ct))
                db.Add(new FarmerSprayRevision{SubmissionId=submission.Id,RevisionNo=submission.RevisionNo,
                    CompanyId=submission.CompanyId,Payload=submission.Payload,RecordedBy=actor.Id,RecordedAt=now});
            return submission;
        },ct);
    }
    private static async Task<IResult> CorrectSprayAmountAsync(Guid id,FarmerCommand<FarmerSprayAmountCorrectionInput> req,
        ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct)
    {
        var actor=await ActorAsync(p,db,ct);if(!Farmer(actor))return Results.Forbid();
        var prior=await OwnSubmissions(db,actor!.Id).AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        if(prior is null)return Problem(404,"SUBMISSION_NOT_FOUND","Submission not found.");
        return await WriteAsync(prior.CompanyId,"FARMER_SPRAY_AMOUNT_CORRECTED:"+id,req,actor,db,clock,async now=>
        {
            var submission=await OwnSubmissions(db,actor.Id).SingleOrDefaultAsync(x=>x.Id==id,ct);
            Require(submission is not null,404,"SUBMISSION_NOT_FOUND","Submission not found.");
            Require(submission!.Version==req.ExpectedVersion,412,"FARMER_RECORD_STALE","Reload the declaration before correcting it.");
            Require(submission.Status=="RECORDED"&&submission.OfficialDeclarationId.HasValue,409,
                "RECORDED_SPRAY_REQUIRED","Only a recorded spray declaration can be corrected.");
            var old=JsonSerializer.Deserialize<FarmerSubmissionInput>(submission.Payload,Json)!;
            Require(req.Payload is not null&&req.Payload.ItemIndex>=0&&req.Payload.ItemIndex<old.Items.Count,400,
                "SPRAY_ITEM_INVALID","Select a product in this declaration.");
            var index=req.Payload!.ItemIndex!.Value;
            Require(old.Items[index].AppliedAmount is null&&string.IsNullOrWhiteSpace(old.Items[index].AppliedUnit),409,
                "SPRAY_AMOUNT_ALREADY_RECORDED","The product amount is already recorded.");
            Require(Pair(req.Payload.AppliedAmount,req.Payload.AppliedUnit,["L","ML","KG","G"]),400,
                "SPRAY_AMOUNT_INVALID","Provide a positive product amount and its unit together.");
            var correctedItems=old.Items.ToArray();
            correctedItems[index]=correctedItems[index] with {AppliedAmount=req.Payload.AppliedAmount,
                AppliedUnit=Clean(req.Payload.AppliedUnit)?.ToUpperInvariant()};
            var corrected=old with {Items=correctedItems};
            var assignment=await AssignmentAsync(submission.AssignmentId,actor.Id,db,clock,ct);
            Require(assignment is not null,403,"ASSIGNMENT_NOT_AVAILABLE","Assignment is no longer active.");
            await ValidateInput(corrected,assignment!,db,clock,ct);
            var formerId=submission.OfficialDeclarationId!.Value;
            Require(await db.SprayDeclarations.AnyAsync(x=>x.Id==formerId&&x.CompanyId==submission.CompanyId&&
                x.PlotSeasonId==assignment!.PlotSeasonId,ct),409,"SPRAY_DECLARATION_NOT_FOUND","Recorded spray declaration is missing.");
            submission.RevisionNo++;
            submission.Version++;
            submission.Payload=JsonSerializer.Serialize(corrected,Json);
            submission.UpdatedAt=now;
            submission.OfficialDeclarationId=await CreateOfficialSprayAsync(corrected,submission,assignment!,actor.Id,
                req.ClientOperationId,now,db,ct,formerId);
            db.Add(new FarmerSprayRevision{SubmissionId=submission.Id,RevisionNo=submission.RevisionNo,
                CompanyId=submission.CompanyId,Payload=submission.Payload,RecordedBy=actor.Id,RecordedAt=now});
            return submission;
        },ct);
    }
    private static async Task<IResult> CorrectRecordedSprayAsync(Guid id, FarmerCommand<FarmerSubmissionInput> req,
        ClaimsPrincipal principal, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var actor = await ActorAsync(principal, db, ct);
        if (!Farmer(actor)) return Results.Forbid();
        var prior = await OwnSubmissions(db, actor!.Id).AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (prior is null) return Problem(404, "SUBMISSION_NOT_FOUND", "Submission not found.");
        return await WriteAsync(prior.CompanyId, "FARMER_SPRAY_RECORD_CORRECTED:" + id, req, actor, db, clock, async now =>
        {
            var submission = await OwnSubmissions(db, actor.Id).SingleOrDefaultAsync(x => x.Id == id, ct);
            Require(submission is not null, 404, "SUBMISSION_NOT_FOUND", "Submission not found.");
            Require(submission!.Version == req.ExpectedVersion, 412, "FARMER_RECORD_STALE", "Reload the declaration before correcting it.");
            Require(submission.Status == "RECORDED" && submission.OfficialDeclarationId.HasValue, 409,
                "RECORDED_SPRAY_REQUIRED", "Only a recorded spray declaration can be corrected.");
            Require(req.Payload is not null && req.Payload.AssignmentId == submission.AssignmentId &&
                !req.Payload.NoSpraysConfirmed, 400, "SPRAY_CORRECTION_INVALID",
                "Keep the same plot-season and provide the corrected spray details.");
            var assignment = await AssignmentAsync(submission.AssignmentId, actor.Id, db, clock, ct);
            Require(assignment is not null, 403, "ASSIGNMENT_NOT_AVAILABLE", "Assignment is no longer active.");
            var correctedInput = req.Payload!;
            await ValidateInput(correctedInput, assignment!, db, clock, ct);
            var payload = JsonSerializer.Serialize(correctedInput, Json);
            Require(payload != submission.Payload, 409, "SPRAY_CORRECTION_UNCHANGED", "The corrected details are unchanged.");
            var formerId = submission.OfficialDeclarationId!.Value;
            Require(await db.SprayDeclarations.AnyAsync(x => x.Id == formerId && x.CompanyId == submission.CompanyId &&
                x.PlotSeasonId == assignment!.PlotSeasonId, ct), 409, "SPRAY_DECLARATION_NOT_FOUND",
                "Recorded spray declaration is missing.");
            submission.RevisionNo++;
            submission.Version++;
            submission.Payload = payload;
            submission.UpdatedAt = now;
            submission.OfficialDeclarationId = await CreateOfficialSprayAsync(correctedInput, submission, assignment!,
                actor.Id, req.ClientOperationId, now, db, ct, formerId);
            db.Add(new FarmerSprayRevision { SubmissionId = submission.Id, RevisionNo = submission.RevisionNo,
                CompanyId = submission.CompanyId, Payload = payload, RecordedBy = actor.Id, RecordedAt = now });
            return submission;
        }, ct);
    }
    private static async Task CheckRecordingConflict(FarmerSubmissionInput input,FarmerPlotSeasonAssignment assignment,AppDbContext db,CancellationToken ct)
    {
        var sprayExists=await CurrentSprayDeclarations.Query(db).AnyAsync(x=>x.CompanyId==assignment.CompanyId&&x.PlotSeasonId==assignment.PlotSeasonId,ct);
        var noSprayPayloads=await (from s in db.Set<FarmerSpraySubmission>()
            join a in db.Set<FarmerPlotSeasonAssignment>() on s.AssignmentId equals a.Id
            where s.CompanyId==assignment.CompanyId&&a.PlotSeasonId==assignment.PlotSeasonId&&
                (s.Status=="RECORDED"||s.Status=="ACCEPTED")&&s.OfficialDeclarationId==null
            select s.Payload).ToArrayAsync(ct);
        var noSprayExists=noSprayPayloads.Any(payload=>JsonSerializer.Deserialize<FarmerSubmissionInput>(payload,Json)?.NoSpraysConfirmed==true);
        Require(!noSprayExists,409,"NO_SPRAY_HISTORY_CONFLICT","A no-spray declaration is already recorded for this plot-season.");
        Require(!input.NoSpraysConfirmed||!sprayExists,409,"SPRAY_HISTORY_CONFLICT","Spray records already exist for this plot-season.");
    }
    private static async Task<Guid?> CreateOfficialSprayAsync(FarmerSubmissionInput input,FarmerSpraySubmission submission,
        FarmerPlotSeasonAssignment assignment,Guid actorId,Guid operationId,DateTimeOffset now,AppDbContext db,CancellationToken ct,
        Guid? supersedesDeclarationId=null)
    {
        if(input.NoSpraysConfirmed)return null;
        var header=new SprayDeclaration{Id=Guid.NewGuid(),CompanyId=assignment.CompanyId,PlotSeasonId=assignment.PlotSeasonId,
            AppliedOn=input.AppliedOn,RecordedBy=actorId,RecordedAt=now,EvidenceRef=Clean(input.EvidenceRef),
            TreatedAreaHa=input.TreatedAreaHa is null?null:decimal.Parse(input.TreatedAreaHa,CultureInfo.InvariantCulture),
            SupersedesDeclarationId=supersedesDeclarationId};
        var items=input.Items.Select(x=>new SprayItem{Id=Guid.NewGuid(),CompanyId=assignment.CompanyId,DeclarationId=header.Id,
            ProductName=Clean(x.ProductName),SubstanceId=x.SubstanceId,
            AppliedAmount=x.AppliedAmount is null?null:decimal.Parse(x.AppliedAmount,CultureInfo.InvariantCulture),
            AppliedUnit=Clean(x.AppliedUnit)?.ToUpperInvariant(),
            LabelConcentration=x.LabelConcentration is null?null:decimal.Parse(x.LabelConcentration,CultureInfo.InvariantCulture),
            LabelConcentrationUnit=Clean(x.LabelConcentrationUnit)?.ToUpperInvariant()}).ToArray();
        var ingredients=input.Items.Zip(items).SelectMany(pair=>pair.First.Ingredients?.Select(i=>new SprayItemIngredient{
            Id=Guid.NewGuid(),CompanyId=assignment.CompanyId,SprayItemId=pair.Second.Id,SubstanceId=i.SubstanceId,
            LabelConcentration=i.LabelConcentration is null?null:decimal.Parse(i.LabelConcentration,CultureInfo.InvariantCulture),
            LabelConcentrationUnit=Clean(i.LabelConcentrationUnit)?.ToUpperInvariant()})??[]).ToArray();
        db.Add(header);db.AddRange(items);db.AddRange(ingredients);
        db.BusinessEvents.Add(new CaptureBusinessEvent{Id=Guid.NewGuid(),CompanyId=assignment.CompanyId,ActorId=actorId,
            EventType="SPRAY_DECLARATION_RECORDED",OccurredAt=now,RecordedAt=now,CorrelationId=operationId,
            Payload=JsonSerializer.Serialize(new{schemaVersion=2,sprayDeclarationId=header.Id,header.PlotSeasonId,
                appliedOn=input.AppliedOn,informationSource="Farmer self-declaration (not laboratory verification)",
                evidenceRef=header.EvidenceRef,treatedAreaHa=input.TreatedAreaHa,
                items=items.Select(x=>new SprayItemResponse(x.Id,x.ProductName,x.SubstanceId,
                    x.AppliedAmount?.ToString(CultureInfo.InvariantCulture),x.AppliedUnit,
                    x.LabelConcentration?.ToString(CultureInfo.InvariantCulture),x.LabelConcentrationUnit,
                    ingredients.Where(i=>i.SprayItemId==x.Id).Select(i=>new SprayIngredientInput(i.SubstanceId,
                        i.LabelConcentration?.ToString(CultureInfo.InvariantCulture),i.LabelConcentrationUnit)).ToArray())),
                farmerUserId=submission.FarmerUserId,submissionId=submission.Id,revisionNo=submission.RevisionNo,
                supersedesDeclarationId},Json)});
        // The declaration is stored within the same transaction before the submission references it.
        await db.SaveChangesAsync(ct);
        return header.Id;
    }
    private static async Task<IResult> CreateSubmissionAsync(FarmerCommand<FarmerSubmissionInput> req,ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Farmer(a))return Results.Forbid();
        if(req.Payload is null)return Problem(400,"FARMER_REQUEST_INVALID","Payload is required.");
        var assignment=await AssignmentAsync(req.Payload.AssignmentId,a!.Id,db,clock,ct);if(assignment is null)return Problem(404,"ASSIGNMENT_NOT_FOUND","Active assignment not found.");
        return await WriteAsync(assignment.CompanyId,"FARMER_SPRAY_DRAFT_CREATED",req,a,db,clock,async now=>
        {
            var current=await AssignmentAsync(req.Payload.AssignmentId,a.Id,db,clock,ct);Require(current is not null,403,"ASSIGNMENT_NOT_AVAILABLE","Assignment is no longer active.");
            await ValidateInput(req.Payload,current!,db,clock,ct);
            var s=new FarmerSpraySubmission{Id=Guid.NewGuid(),CompanyId=current!.CompanyId,AssignmentId=current.Id,FarmerUserId=a.Id,Payload=JsonSerializer.Serialize(req.Payload,Json),CreatedAt=now,UpdatedAt=now};db.Add(s);
            return s;
        },ct);
    }
    private static async Task<IResult> UpdateSubmissionAsync(Guid id,FarmerCommand<FarmerSubmissionInput> req,ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Farmer(a))return Results.Forbid();
        var prior=await OwnSubmissions(db,a!.Id).AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);if(prior is null)return Problem(404,"SUBMISSION_NOT_FOUND","Submission not found.");
        return await WriteAsync(prior.CompanyId,"FARMER_SPRAY_DRAFT_UPDATED:"+id,req,a,db,clock,async now=>
        {
            var s=await OwnedEditable(id,a.Id,req.ExpectedVersion,db,clock,ct);Require(s.Status is "DRAFT" or "NEEDS_INFORMATION",409,"SUBMISSION_IMMUTABLE","Only a draft or requested supplement can be edited.");
            Require(req.Payload.AssignmentId==s.AssignmentId,400,"ASSIGNMENT_IMMUTABLE","The submission assignment cannot be changed.");
            var assignment=await AssignmentAsync(s.AssignmentId,a.Id,db,clock,ct);await ValidateInput(req.Payload,assignment!,db,clock,ct);
            s.Payload=JsonSerializer.Serialize(req.Payload,Json);s.Version++;s.UpdatedAt=now;return s;
        },ct);
    }
    private static async Task<FarmerSpraySubmission> OwnedEditable(Guid id,Guid user,int version,AppDbContext db,TimeProvider clock,CancellationToken ct)
    {
        var s=await OwnSubmissions(db,user).SingleOrDefaultAsync(x=>x.Id==id,ct);Require(s is not null,404,"SUBMISSION_NOT_FOUND","Submission not found.");Version(s!.Version,version);
        Require(await AssignmentAsync(s.AssignmentId,user,db,clock,ct) is not null,403,"ASSIGNMENT_NOT_AVAILABLE","Assignment is no longer active.");return s;
    }
    private static async Task<IResult> SubmitAsync(Guid id,FarmerCommand<FarmerEmptyInput> req,ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct)=>await ChangeState(id,req,p,db,clock,ct,true);
    private static async Task<IResult> WithdrawAsync(Guid id,FarmerCommand<FarmerEmptyInput> req,ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct)=>await ChangeState(id,req,p,db,clock,ct,false);
    private static async Task<IResult> ChangeState(Guid id,FarmerCommand<FarmerEmptyInput> req,ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct,bool submit)
    {
        var a=await ActorAsync(p,db,ct);if(!Farmer(a))return Results.Forbid();var prior=await OwnSubmissions(db,a!.Id).AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id,ct);
        if(prior is null)return Problem(404,"SUBMISSION_NOT_FOUND","Submission not found.");
        return await WriteAsync(prior.CompanyId,(submit?"FARMER_SPRAY_SUBMITTED:":"FARMER_SPRAY_WITHDRAWN:")+id,req,a,db,clock,async now=>
        {
            var s=await OwnedEditable(id,a.Id,req.ExpectedVersion,db,clock,ct);
            Require(submit?s.Status is "DRAFT" or "NEEDS_INFORMATION":s.Status is "DRAFT" or "SUBMITTED" or "NEEDS_INFORMATION",409,"SUBMISSION_STATE_INVALID","The action is not allowed in this state.");
            if(submit)
            {
                var input=JsonSerializer.Deserialize<FarmerSubmissionInput>(s.Payload,Json)!;var assignment=await AssignmentAsync(s.AssignmentId,a.Id,db,clock,ct);await ValidateInput(input,assignment!,db,clock,ct);
                if(s.Status=="NEEDS_INFORMATION")s.RevisionNo++;
                db.Add(new FarmerSprayRevision{SubmissionId=s.Id,RevisionNo=s.RevisionNo,CompanyId=s.CompanyId,Payload=s.Payload,RecordedBy=a.Id,RecordedAt=now});
            }
            s.Status=submit?"SUBMITTED":"WITHDRAWN";s.Version++;s.UpdatedAt=now;
            db.Add(new FarmerSprayReviewEvent{Id=Guid.NewGuid(),SubmissionId=s.Id,CompanyId=s.CompanyId,RevisionNo=s.RevisionNo,Action=s.Status,ActorId=a.Id,RecordedAt=now});return s;
        },ct);
    }
    private static void Version(int actual,int expected)=>Require(expected>0 && actual==expected,412,"FARMER_RECORD_STALE","Reload the record before changing it.");
    private static void Reason(string? reason)=>Require(Clean(reason) is {Length:>0 and <=2000},400,"REASON_REQUIRED","Provide a reason of at most 2000 characters.");
    private static async Task<IResult> ReviewsAsync(int? page,int? pageSize,Guid? farmerId,ClaimsPrincipal p,AppDbContext db,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Staff(a))return Results.Forbid();var pg=page??1;var size=pageSize??25;if(pg<1||pg>100000||size<1||size>100)return Problem(400,"PAGINATION_INVALID","Invalid pagination.");
        var rows=await db.Set<FarmerSpraySubmission>().AsNoTracking().Where(x=>x.CompanyId==a!.CompanyId &&
            (!farmerId.HasValue || db.Set<FarmerPlotSeasonAssignment>().Any(assignment => assignment.Id==x.AssignmentId &&
                db.Set<FarmerAccessLink>().Any(link => link.Id==assignment.AccessLinkId && link.FarmerId==farmerId.Value && link.CompanyId==a.CompanyId))))
            .OrderByDescending(x=>x.UpdatedAt).ThenBy(x=>x.Id).Skip((pg-1)*size).Take(size+1).ToArrayAsync(ct);
        return Results.Ok(new {items=rows.Take(size),page=pg,pageSize=size,hasMore=rows.Length>size});
    }
    private static IQueryable<SprayDeclaration> CandidateDeclarations(AppDbContext db,Guid companyId,Guid plotSeasonId,FarmerSubmissionInput input)
    {
        if(input.NoSpraysConfirmed) return CurrentSprayDeclarations.Query(db).Where(x=>false);
        var substances=input.Items.Where(x=>x.SubstanceId.HasValue).Select(x=>x.SubstanceId!.Value).Distinct().ToArray();
        var products=input.Items.Select(x=>Clean(x.ProductName)?.ToLowerInvariant()).OfType<string>().Distinct().ToArray();
        var matchingIds=db.SprayItems.Where(x=>x.CompanyId==companyId &&
            (x.SubstanceId.HasValue && substances.Contains(x.SubstanceId.Value) || x.ProductName!=null && products.Contains(x.ProductName.ToLower())))
            .Select(x=>x.DeclarationId);
        return CurrentSprayDeclarations.Query(db).Where(x=>x.CompanyId==companyId && x.PlotSeasonId==plotSeasonId && x.AppliedOn==input.AppliedOn && matchingIds.Contains(x.Id));
    }
    private static async Task<IResult> ReviewDetailAsync(Guid id,ClaimsPrincipal p,AppDbContext db,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Staff(a))return Results.Forbid();var s=await db.Set<FarmerSpraySubmission>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id && x.CompanyId==a!.CompanyId,ct);
        if(s is null)return Problem(404,"SUBMISSION_NOT_FOUND","Submission not found.");
        var assignment=await db.Set<FarmerPlotSeasonAssignment>().AsNoTracking().SingleAsync(x=>x.Id==s.AssignmentId,ct);
        var input=JsonSerializer.Deserialize<FarmerSubmissionInput>(s.Payload,Json)!;
        var candidates=await CandidateDeclarations(db,s.CompanyId,assignment.PlotSeasonId,input).AsNoTracking()
            .Select(x=>new{x.Id,x.AppliedOn,x.EvidenceRef}).Take(100).ToArrayAsync(ct);
        var reviews=await db.Set<FarmerSprayReviewEvent>().AsNoTracking().Where(x=>x.SubmissionId==id).OrderBy(x=>x.RecordedAt).ToArrayAsync(ct);
        var corrections=await db.Set<FarmerSprayCorrectionRequest>().AsNoTracking().Where(x=>x.SubmissionId==id).ToArrayAsync(ct);
        return Results.Ok(new{submission=s,candidates,reviews,corrections});
    }
    private static async Task<IResult> ReviewAsync(Guid id,FarmerCommand<FarmerReviewInput> req,ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Staff(a))return Results.Forbid();
        return await WriteAsync(a!.CompanyId!.Value,"FARMER_SPRAY_REVIEWED:"+id,req,a,db,clock,async now=>
        {
            var s=await db.Set<FarmerSpraySubmission>().SingleOrDefaultAsync(x=>x.Id==id&&x.CompanyId==a.CompanyId,ct);
            Require(s is not null,404,"SUBMISSION_NOT_FOUND","Submission not found.");Version(s!.Version,req.ExpectedVersion);
            Require(s.Status=="SUBMITTED",409,"SUBMISSION_STATE_INVALID","Only the current submitted revision can be reviewed.");
            var action=req.Payload.Action;Require(action is "ACCEPT_NEW" or "LINK_EXISTING" or "NEEDS_INFORMATION" or "REJECTED",400,"REVIEW_ACTION_INVALID","Unknown review action.");
            var assignment=await db.Set<FarmerPlotSeasonAssignment>().SingleAsync(x=>x.Id==s.AssignmentId,ct);
            Require(assignment.Status=="ACTIVE" && await db.Set<FarmerAccessLink>().AnyAsync(x=>x.Id==assignment.AccessLinkId&&x.Status=="ACTIVE",ct),409,"ASSIGNMENT_NOT_AVAILABLE","Access was revoked; the submission cannot be accepted.");
            Require(await db.PlotSeasons.AnyAsync(x=>x.Id==assignment.PlotSeasonId&&x.CompanyId==s.CompanyId,ct),409,"PLOT_SEASON_NOT_AVAILABLE","The source plot-season is no longer available.");
            Require(await db.Users.AnyAsync(x=>x.Id==s.FarmerUserId&&x.IsActive&&x.Role==Roles.Farmer&&x.OrganizationId==null,ct),409,"FARMER_NOT_ACTIVE","The submitting Farmer account is no longer active.");
            var input=JsonSerializer.Deserialize<FarmerSubmissionInput>(s.Payload,Json)!;
            await ValidateInput(input,assignment,db,clock,ct);
            var hasCandidates=await CandidateDeclarations(db,s.CompanyId,assignment.PlotSeasonId,input).AnyAsync(ct);
            if(action!="ACCEPT_NEW"||hasCandidates)Reason(req.Payload.Reason);
            Guid? declarationId=null;
            if(input.NoSpraysConfirmed)
            {
                Require(action is "ACCEPT_NEW" or "NEEDS_INFORMATION" or "REJECTED",400,"REVIEW_ACTION_INVALID","A no-spray declaration cannot link to a spray record.");
                if(action=="ACCEPT_NEW")
                {
                    Require(!await db.SprayDeclarations.AnyAsync(x=>x.CompanyId==s.CompanyId&&x.PlotSeasonId==assignment.PlotSeasonId,ct),409,"SPRAY_HISTORY_CONFLICT","Spray records already exist for this plot-season.");
                    Reason(req.Payload.Reason);
                }
            }
            if(action=="LINK_EXISTING")
            {
                var existing=await CandidateDeclarations(db,s.CompanyId,assignment.PlotSeasonId,input).SingleOrDefaultAsync(x=>x.Id==req.Payload.ExistingDeclarationId,ct);
                Require(existing is not null,400,"DECLARATION_NOT_AVAILABLE","Select an existing declaration with the same plot-season, date and active substance or product.");declarationId=existing!.Id;
            }
            else if(action=="ACCEPT_NEW" && !input.NoSpraysConfirmed)
            {
                var header=new SprayDeclaration{Id=Guid.NewGuid(),CompanyId=s.CompanyId,PlotSeasonId=assignment.PlotSeasonId,AppliedOn=input.AppliedOn,RecordedBy=a.Id,RecordedAt=now,EvidenceRef=Clean(input.EvidenceRef),
                    TreatedAreaHa=input.TreatedAreaHa is null?null:decimal.Parse(input.TreatedAreaHa,CultureInfo.InvariantCulture)};
                var items=input.Items.Select(x=>new SprayItem{Id=Guid.NewGuid(),CompanyId=s.CompanyId,DeclarationId=header.Id,ProductName=Clean(x.ProductName),SubstanceId=x.SubstanceId,
                    AppliedAmount=x.AppliedAmount is null?null:decimal.Parse(x.AppliedAmount,CultureInfo.InvariantCulture),AppliedUnit=Clean(x.AppliedUnit)?.ToUpperInvariant(),
                    LabelConcentration=x.LabelConcentration is null?null:decimal.Parse(x.LabelConcentration,CultureInfo.InvariantCulture),LabelConcentrationUnit=Clean(x.LabelConcentrationUnit)?.ToUpperInvariant()}).ToArray();
                var ingredients=input.Items.Zip(items).SelectMany(pair=>pair.First.Ingredients?.Select(i=>new SprayItemIngredient{
                    Id=Guid.NewGuid(),CompanyId=s.CompanyId,SprayItemId=pair.Second.Id,SubstanceId=i.SubstanceId,
                    LabelConcentration=i.LabelConcentration is null?null:decimal.Parse(i.LabelConcentration,CultureInfo.InvariantCulture),
                    LabelConcentrationUnit=Clean(i.LabelConcentrationUnit)?.ToUpperInvariant()})??[]).ToArray();
                db.Add(header);db.AddRange(items);db.AddRange(ingredients);
                db.BusinessEvents.Add(new CaptureBusinessEvent{Id=Guid.NewGuid(),CompanyId=s.CompanyId,ActorId=a.Id,EventType="SPRAY_DECLARATION_RECORDED",OccurredAt=now,RecordedAt=now,CorrelationId=req.ClientOperationId,
                    Payload=JsonSerializer.Serialize(new{schemaVersion=2,sprayDeclarationId=header.Id,header.PlotSeasonId,appliedOn=input.AppliedOn,informationSource="Farmer self-declaration (received, not laboratory verification)",evidenceRef=header.EvidenceRef,
                        treatedAreaHa=input.TreatedAreaHa,items=items.Select(x=>new SprayItemResponse(x.Id,x.ProductName,x.SubstanceId,x.AppliedAmount?.ToString(CultureInfo.InvariantCulture),x.AppliedUnit,x.LabelConcentration?.ToString(CultureInfo.InvariantCulture),x.LabelConcentrationUnit,
                            ingredients.Where(i=>i.SprayItemId==x.Id).Select(i=>new SprayIngredientInput(i.SubstanceId,i.LabelConcentration?.ToString(CultureInfo.InvariantCulture),i.LabelConcentrationUnit)).ToArray())),farmerUserId=s.FarmerUserId,reviewedBy=a.Id,submissionId=s.Id,revisionNo=s.RevisionNo},Json)});
                // Persist the official declaration before updating the submission FK; still inside WriteAsync transaction.
                await db.SaveChangesAsync(ct);
                declarationId=header.Id;
            }
            s.Status=declarationId.HasValue || input.NoSpraysConfirmed && action=="ACCEPT_NEW"?"ACCEPTED":action;s.OfficialDeclarationId=declarationId;s.Version++;s.UpdatedAt=now;
            db.Add(new FarmerSprayReviewEvent{Id=Guid.NewGuid(),SubmissionId=id,CompanyId=s.CompanyId,RevisionNo=s.RevisionNo,Action=action,Reason=Clean(req.Payload.Reason),ActorId=a.Id,RecordedAt=now,DeclarationId=declarationId});
            return s;
        },ct);
    }
    private static async Task<IResult> MyCorrectionsAsync(ClaimsPrincipal p,AppDbContext db,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Farmer(a))return Results.Forbid();
        var owned=OwnSubmissions(db,a!.Id).Select(x=>x.Id);
        var rows=await db.Set<FarmerSprayCorrectionRequest>().AsNoTracking().Where(x=>x.FarmerUserId==a.Id&&owned.Contains(x.SubmissionId)).OrderByDescending(x=>x.RecordedAt).Take(100).ToArrayAsync(ct);
        return Results.Ok(new{items=rows});
    }
    private static async Task<IResult> CorrectionAsync(FarmerCommand<FarmerCorrectionInput> req,ClaimsPrincipal p,AppDbContext db,TimeProvider clock,CancellationToken ct)
    {
        var a=await ActorAsync(p,db,ct);if(!Farmer(a))return Results.Forbid();
        if(req.Payload is null)return Problem(400,"FARMER_REQUEST_INVALID","Payload is required.");
        var s=await OwnSubmissions(db,a!.Id).SingleOrDefaultAsync(x=>x.Id==req.Payload.SubmissionId,ct);
        if(s is null)return Problem(404,"SUBMISSION_NOT_FOUND","Submission not found.");
        return await WriteAsync(s.CompanyId,"FARMER_SPRAY_CORRECTION_REQUESTED",req,a,db,clock,async now=>
        {
            Require(s.Status=="ACCEPTED"&&s.OfficialDeclarationId.HasValue,409,"ACCEPTED_SUBMISSION_REQUIRED","A correction request must reference an accepted submission.");Reason(req.Payload.Reason);
            Require(await db.Set<FarmerAccessLink>().AnyAsync(x=>x.UserId==a.Id&&x.CompanyId==s.CompanyId&&x.Status=="ACTIVE",ct),403,"FARMER_ACCESS_REVOKED","Access has been revoked.");
            var c=new FarmerSprayCorrectionRequest{Id=Guid.NewGuid(),CompanyId=s.CompanyId,FarmerUserId=a.Id,SubmissionId=s.Id,OfficialDeclarationId=s.OfficialDeclarationId!.Value,Reason=req.Payload.Reason.Trim(),RecordedAt=now};db.Add(c);return c;
        },ct);
    }
}
