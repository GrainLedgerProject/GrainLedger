using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GrainLedger.Api.Features.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static GrainLedger.Api.Features.Capture.ProcurementCostValues;

namespace GrainLedger.Api.Features.Capture;

public static partial class ProcurementCostEndpoints
{
    private const string ReadPermission = "procurement-costs.read";
    private const string WritePermission = "procurement-costs.write";
    private sealed record Mutation(string? DeviceId, Guid OperationId, DateTimeOffset CapturedAt, int Schema,
        Guid RecordId, string Action, string? Category, Guid? ItemId, int? ExpectedVersion,
        string? Currency, string? Price, string? Amount, DateOnly OccurredOn,
        string? Description, string? EvidenceRef, string? Reason);

    public static IEndpointRouteBuilder MapProcurementCostEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/api/procurement-costs/report", ReportAsync).RequireAuthorization(ReadPermission)
            .AddEndpointFilter<NoStoreFilter>().WithTags("Procurement costs");
        endpoints.MapGet("/api/procurement-costs/report.csv", ExportReportAsync).RequireAuthorization(ReadPermission)
            .AddEndpointFilter<NoStoreFilter>().WithTags("Procurement costs");
        var routes = endpoints.MapGroup("/api/procurements/{procurementId:guid}/costs").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Procurement costs");
        routes.MapGet("", ListAsync).RequireAuthorization(ReadPermission);
        routes.MapGet("/{costId:guid}/history", HistoryAsync).RequireAuthorization(ReadPermission);
        routes.MapPost("", (Guid procurementId, CreateProcurementCostRequest request,
            ClaimsPrincipal principal, AppDbContext db, TimeProvider clock, CancellationToken ct) =>
            request.Payload is not { } p ? Task.FromResult<IResult>(Results.ValidationProblem(new Dictionary<string, string[]> { ["payload"] = ["Cost details are required."] })) :
            MutateAsync(procurementId, new(request.DeviceId, request.ClientOperationId, request.CapturedAt,
                request.PayloadSchemaVersion, p.EntityId, "CREATE", p.Category, p.ProcurementItemId, null,
                p.Currency, p.UnitPricePerKg, p.Amount, p.OccurredOn, p.Description, p.EvidenceRef, null), principal, db, clock, ct))
            .RequireAuthorization(WritePermission);
        routes.MapPost("/{costId:guid}/revisions", (Guid procurementId, Guid costId, ReviseProcurementCostRequest request,
            ClaimsPrincipal principal, AppDbContext db, TimeProvider clock, CancellationToken ct) =>
            request.Payload is not { } p ? Task.FromResult<IResult>(Results.ValidationProblem(new Dictionary<string, string[]> { ["payload"] = ["Revision details are required."] })) :
            MutateAsync(procurementId, new(request.DeviceId, request.ClientOperationId, request.CapturedAt,
                request.PayloadSchemaVersion, costId, "REVISE", null, null, p.ExpectedVersion,
                p.Currency, p.UnitPricePerKg, p.Amount, p.OccurredOn, p.Description, p.EvidenceRef, p.Reason), principal, db, clock, ct))
            .RequireAuthorization(WritePermission);
        routes.MapPost("/{costId:guid}/void", (Guid procurementId, Guid costId, VoidProcurementCostRequest request,
            ClaimsPrincipal principal, AppDbContext db, TimeProvider clock, CancellationToken ct) =>
            request.Payload is not { } p ? Task.FromResult<IResult>(Results.ValidationProblem(new Dictionary<string, string[]> { ["payload"] = ["Void details are required."] })) :
            MutateAsync(procurementId, new(request.DeviceId, request.ClientOperationId, request.CapturedAt,
                request.PayloadSchemaVersion, costId, "VOID", null, null, p.ExpectedVersion,
                null, null, null, default, null, null, p.Reason), principal, db, clock, ct))
            .RequireAuthorization(WritePermission);
        return endpoints;
    }

    private static async Task<Guid?> ScopeAsync(Guid procurementId, ClaimsPrincipal principal, AppDbContext db,
        string permission, CancellationToken ct)
    {
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId)) return null;
        var actor = await db.Users.AsNoTracking().Where(x => x.Id == actorId && x.IsActive)
            .Select(x => new { x.OrganizationId, x.Role }).SingleOrDefaultAsync(ct);
        if (actor?.OrganizationId is not { } companyId ||
            actor.Role is not (Roles.PurchasingStaff or Roles.CustomerManager) ||
            !await CropSeasonEndpoints.HasPermissionInTransactionAsync(db, actorId, permission, companyId, ct: ct)) return null;
        var exists = await db.Procurements.AsNoTracking().AnyAsync(x => x.Id == procurementId && x.CompanyId == companyId &&
            (actor.Role == Roles.CustomerManager || x.ReceivedBy == actorId), ct);
        return exists ? companyId : null;
    }

    private static bool PageValues(int? page, int? pageSize, out int p, out int size)
    {
        p = page ?? 1; size = pageSize ?? 25;
        return p > 0 && size is > 0 and <= 100 && (long)(p - 1) * size <= int.MaxValue;
    }

    private static IQueryable<LatestCost> Latest(AppDbContext db, Guid procurementId, Guid companyId) =>
        from record in db.Set<ProcurementCostRecord>().AsNoTracking()
        join revision in db.Set<ProcurementCostRevision>().AsNoTracking()
            on new { CostRecordId = record.Id, RevisionNo = record.CurrentRevision }
            equals new { revision.CostRecordId, revision.RevisionNo }
        where record.ProcurementId == procurementId && record.CompanyId == companyId && revision.CompanyId == companyId
        select new LatestCost { Record = record, Revision = revision };
    private sealed class LatestCost
    {
        public ProcurementCostRecord Record { get; set; } = null!;
        public ProcurementCostRevision Revision { get; set; } = null!;
    }

    private static async Task<IResult> ListAsync(Guid procurementId, int? page, int? pageSize,
        ClaimsPrincipal principal, AppDbContext db, CancellationToken ct)
    {
        if (!PageValues(page, pageSize, out var p, out var size)) return Invalid("query", "Invalid pagination.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Use the same receipt-scoped lock as writers for a coherent page and totals.
        await LockReceiptAsync(db, procurementId, ct);
        var company = await ScopeAsync(procurementId, principal, db, ReadPermission, ct);
        if (company is null) return Missing();
        var query = Latest(db, procurementId, company.Value);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(x => x.Record.Id).Skip((p - 1) * size).Take(size).ToArrayAsync(ct);
        var active = query.Where(x => x.Record.Status == "ACTIVE");
        var purchase = await active.Where(x => x.Record.Category == "PURCHASE").SumAsync(x => (decimal?)x.Revision.Amount, ct) ?? 0;
        var additional = await active.Where(x => x.Record.Category != "PURCHASE").SumAsync(x => (decimal?)x.Revision.Amount, ct) ?? 0;
        var lineCount = await db.ProcurementItems.CountAsync(x => x.CompanyId == company && x.ProcurementId == procurementId, ct);
        var priced = await active.CountAsync(x => x.Record.Category == "PURCHASE", ct);
        return Results.Ok(new ProcurementCostsResponse(procurementId, "VND", rows.Select(x => Response(x.Record, x.Revision)).ToArray(),
            p, size, total, (long)p * size < total, Number(purchase), Number(additional), Number(purchase + additional),
            priced, lineCount, priced == 0 ? "NOT_RECORDED" : priced == lineCount ? "COMPLETE" : "PARTIAL"));
    }

    private static async Task<IResult> HistoryAsync(Guid procurementId, Guid costId, int? page, int? pageSize,
        ClaimsPrincipal principal, AppDbContext db, CancellationToken ct)
    {
        if (!PageValues(page, pageSize, out var p, out var size)) return Invalid("query", "Invalid pagination.");
        var company = await ScopeAsync(procurementId, principal, db, ReadPermission, ct);
        if (company is null) return Missing();
        var record = await db.Set<ProcurementCostRecord>().AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == costId && x.CompanyId == company && x.ProcurementId == procurementId, ct);
        if (record is null) return Missing();
        var query = db.Set<ProcurementCostRevision>().AsNoTracking().Where(x => x.CostRecordId == costId && x.CompanyId == company);
        var count = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.RevisionNo).Skip((p - 1) * size).Take(size).ToArrayAsync(ct);
        return Results.Ok(new ProcurementCostHistoryResponse(costId, rows.Select(x => Response(record, x)).ToArray(),
            p, size, count, (long)p * size < count));
    }

    private static async Task LockReceiptAsync(AppDbContext db, Guid procurementId, CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"PROCUREMENT_COST:" + procurementId.ToString("N")}, 0))", ct);

    private static async Task<IResult> MutateAsync(Guid procurementId, Mutation value, ClaimsPrincipal principal,
        AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.ToOffset(TimeSpan.FromHours(7)).Date);
        var device = Clean(value.DeviceId);
        var description = Clean(value.Description); var evidence = Clean(value.EvidenceRef); var reason = Clean(value.Reason);
        if (device is null || device.Length > 200 || value.OperationId == Guid.Empty || value.RecordId == Guid.Empty ||
            value.Schema != 1 || value.CapturedAt == default || value.CapturedAt > now.AddMinutes(1))
            return Invalid("request", "A valid device, operation, schema version 1 and captured time are required.");
        if (description?.Length > 2000 || evidence?.Length > 500 || reason?.Length > 2000)
            return Invalid("payload", "Description/reason may contain up to 2000 characters; evidence reference up to 500.");
        if (value.Action != "CREATE" && (value.ExpectedVersion is null or < 1 || reason is null))
            return Invalid("payload", "A current expected version and a reason are required.");
        if (value.Action != "VOID" && (value.Currency != "VND" || value.OccurredOn == default || value.OccurredOn > today))
            return Invalid("payload", "Use VND and an occurrence date that is not in the future.");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockReceiptAsync(db, procurementId, ct);
        var company = await ScopeAsync(procurementId, principal, db, WritePermission, ct);
        if (company is null) return Missing();
        var actorId = Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var operationKey = $"{company.Value:N}:{device}:{value.OperationId:N}";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({operationKey}, 0))", ct);
        // Hash the complete submitted intent, independent of current mutable cost state.
        var canonical = JsonSerializer.Serialize(new { operationType = "PROCUREMENT_COST_" + value.Action,
            procurementId, value.RecordId, value.Category, value.ItemId, value.ExpectedVersion,
            value.Currency, value.Price, value.Amount, value.OccurredOn, description, evidence, reason,
            capturedAt = value.CapturedAt.ToUniversalTime(), payloadSchemaVersion = value.Schema });
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
        var prior = await db.OfflineOperations.AsNoTracking().SingleOrDefaultAsync(x => x.CompanyId == company &&
            x.DeviceId == device && x.ClientOperationId == value.OperationId, ct);
        if (prior is not null)
        {
            if (prior.SubmittedBy != actorId) return Results.Forbid();
            if (prior.PayloadHash != hash) return Problem(409, "OPERATION_CONFLICT", "The operation ID was used with different content.");
            return prior.Status == "APPLIED" && prior.ResultPayload is not null
                ? Results.Ok(JsonSerializer.Deserialize<ProcurementCostResponse>(prior.ResultPayload))
                : Problem(409, "OPERATION_NOT_APPLIED", "The operation has no accepted result.");
        }

        ProcurementCostRecord record;
        ProcurementCostRevision? previous = null;
        if (value.Action == "CREATE")
        {
            if (value.Category is not ("PURCHASE" or "TRANSPORT" or "HANDLING" or "OTHER"))
                return Invalid("payload.category", "Select PURCHASE, TRANSPORT, HANDLING or OTHER.");
            if ((value.Category == "PURCHASE") != value.ItemId.HasValue || value.ItemId == Guid.Empty)
                return Invalid("payload.procurementItemId", "Only PURCHASE costs must identify a procurement line.");
            if (await db.Set<ProcurementCostRecord>().AnyAsync(x => x.Id == value.RecordId, ct))
                return Problem(409, "ENTITY_ALREADY_EXISTS", "This cost record ID already exists.");
            if (value.Category == "PURCHASE" && await db.Set<ProcurementCostRecord>().AnyAsync(x =>
                x.CompanyId == company && x.ProcurementId == procurementId && x.ProcurementItemId == value.ItemId &&
                x.Category == "PURCHASE" && x.Status == "ACTIVE", ct))
                return Problem(409, "PURCHASE_COST_EXISTS", "This line already has a current purchase cost. Revise it instead.");
            record = new() { Id = value.RecordId, CompanyId = company.Value, ProcurementId = procurementId,
                ProcurementItemId = value.ItemId, Category = value.Category, Status = "ACTIVE", CurrentRevision = 1 };
        }
        else
        {
            record = (await db.Set<ProcurementCostRecord>().SingleOrDefaultAsync(x => x.Id == value.RecordId &&
                x.CompanyId == company && x.ProcurementId == procurementId, ct))!;
            if (record is null) return Missing();
            if (record.CurrentRevision != value.ExpectedVersion) return Problem(412, "COST_STALE", "Reload the cost before changing it.");
            if (record.Status == "VOID") return Problem(409, "COST_VOID", "A void cost cannot be revised or voided again.");
            previous = await db.Set<ProcurementCostRevision>().AsNoTracking().SingleAsync(x =>
                x.CostRecordId == record.Id && x.RevisionNo == record.CurrentRevision && x.CompanyId == company, ct);
            record.CurrentRevision++;
        }

        decimal? quantity = null, price = null; decimal amount;
        if (value.Action == "VOID") { quantity = previous!.QuantityBasisKg; price = previous.UnitPricePerKg; amount = previous.Amount; record.Status = "VOID"; }
        else if (record.Category == "PURCHASE")
        {
            if (value.Amount is not null || !TryPrice(value.Price, out var parsedPrice))
                return Invalid("payload.unitPricePerKg", "Provide a nonnegative price with up to six decimal places; amount is calculated by the server.");
            if (parsedPrice == 0 && description is null) return Invalid("payload.description", "Explain a zero purchase price.");
            quantity = previous?.QuantityBasisKg ?? await db.ProcurementItems.AsNoTracking()
                .Where(x => x.Id == record.ProcurementItemId && x.ProcurementId == procurementId && x.CompanyId == company)
                .Select(x => (decimal?)x.NetMassKg).SingleOrDefaultAsync(ct);
            if (quantity is null) return Invalid("payload.procurementItemId", "The line does not belong to this receipt.");
            price = parsedPrice;
            if (!TryPurchaseAmount(quantity.Value, price.Value, out amount)) return Invalid("payload.unitPricePerKg", "The calculated amount exceeds the supported VND range.");
        }
        else
        {
            if (value.Price is not null || !TryAmount(value.Amount, out amount))
                return Invalid("payload.amount", "Enter a positive whole-VND amount; unit price is not used for this category.");
            if (record.Category == "OTHER" && description is null) return Invalid("payload.description", "Describe the other expense.");
        }
        var others = await Latest(db, procurementId, company.Value).Where(x => x.Record.Status == "ACTIVE" && x.Record.Id != record.Id)
            .SumAsync(x => (decimal?)x.Revision.Amount, ct) ?? 0;
        if (value.Action != "VOID" && others + amount > MaxAmount) return Invalid("payload.amount", "The receipt total exceeds the supported VND range.");

        var businessEvent = new CaptureBusinessEvent { CompanyId = company, ActorId = actorId,
            EventType = "PROCUREMENT_COST_" + value.Action, OccurredAt = value.CapturedAt.ToUniversalTime(),
            RecordedAt = now, CorrelationId = value.OperationId, Payload = canonical };
        var revision = new ProcurementCostRevision { CostRecordId = record.Id, RevisionNo = record.CurrentRevision,
            CompanyId = company.Value, Action = value.Action, Currency = "VND", QuantityBasisKg = quantity,
            UnitPricePerKg = price, Amount = amount, OccurredOn = value.Action == "VOID" ? previous!.OccurredOn : value.OccurredOn,
            Description = value.Action == "VOID" ? previous!.Description : description,
            EvidenceRef = value.Action == "VOID" ? previous!.EvidenceRef : evidence, Reason = reason,
            RecordedBy = actorId, RecordedAt = now, EventId = businessEvent.Id };
        var response = Response(record, revision);
        if (value.Action == "CREATE") db.Set<ProcurementCostRecord>().Add(record);
        db.BusinessEvents.Add(businessEvent);
        db.Set<ProcurementCostRevision>().Add(revision);
        db.OfflineOperations.Add(new CaptureOperation { CompanyId = company.Value, SubmittedBy = actorId,
            DeviceId = device, ClientOperationId = value.OperationId, PayloadHash = hash, Payload = canonical,
            CapturedAt = value.CapturedAt.ToUniversalTime(), ReceivedAt = now, Status = "APPLIED",
            AppliedEventId = businessEvent.Id, ResultPayload = JsonSerializer.Serialize(response) });
        try { await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct); }
        catch (DbUpdateConcurrencyException) { return Problem(412, "COST_STALE", "Reload the cost before changing it."); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { return Problem(409, "COST_CONFLICT", "A conflicting cost record already exists. Reload the receipt."); }
        return value.Action == "CREATE" ? Results.Created($"/api/procurements/{procurementId}/costs/{record.Id}/history", response) : Results.Ok(response);
    }

    private static ProcurementCostResponse Response(ProcurementCostRecord record, ProcurementCostRevision revision) =>
        new(record.Id, record.ProcurementId, record.ProcurementItemId, record.Category,
            revision.Action == "VOID" ? "VOID" : "ACTIVE", revision.RevisionNo, revision.Action, revision.Currency,
            revision.QuantityBasisKg is { } q ? Number(q) : null, revision.UnitPricePerKg is { } p ? Number(p) : null,
            Number(revision.Amount), revision.OccurredOn, revision.Description, revision.EvidenceRef,
            revision.Reason, revision.RecordedBy, revision.RecordedAt);
    private static IResult Missing() => Problem(404, "COST_SCOPE_NOT_FOUND", "The receipt or cost record is not available.");
    private static IResult Invalid(string field, string message) => Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });
    private static IResult Problem(int status, string code, string title) => Results.Problem(statusCode: status, title: title, extensions: new Dictionary<string, object?> { ["code"] = code });
}
