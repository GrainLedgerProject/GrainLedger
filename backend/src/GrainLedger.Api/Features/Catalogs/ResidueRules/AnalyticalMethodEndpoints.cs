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

namespace GrainLedger.Api.Features.Catalogs;

public static class AnalyticalMethodEndpoints
{
    public static IEndpointRouteBuilder MapAnalyticalMethodEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/analytical-methods").RequireAuthorization()
            .AddEndpointFilter<NoStoreFilter>().AddEndpointFilter<MutationAntiforgeryFilter>()
            .WithTags("Controlled analytical methods");
        ResiduePolicyPackEndpoints.DocumentListFilters(group.MapGet("", ListAsync), ("activeOnly", "boolean"));
        group.MapPost("", CreateAsync).RequireAuthorization(Permissions.ResiduePolicyManage);
        group.MapPatch("/{id:guid}/status", SetStatusAsync).RequireAuthorization(Permissions.ResiduePolicyManage);
        return endpoints;
    }

    private static async Task<IResult> ListAsync(HttpContext http, AppDbContext db, CancellationToken ct)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        var activeOnly = http.Request.Query.TryGetValue("activeOnly", out var raw) &&
            bool.TryParse(raw.ToString(), out var parsed) && parsed;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        if (!await CanReadMethodsAsync(connection, transaction, actor, ct))
            return Results.Forbid();
        var items = await ReadAllAsync(connection, transaction, activeOnly, ct);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> CreateAsync(CreateAnalyticalMethodRequest request, HttpContext http,
        AppDbContext db, CancellationToken ct)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        var code = request.Code?.Trim() ?? "";
        var displayName = request.DisplayName?.Trim() ?? "";
        var errors = new Dictionary<string, string[]>();
        if (request.Id == Guid.Empty) errors["id"] = ["Nonempty method ID required."];
        if (string.IsNullOrWhiteSpace(code) || code.Length > 100) errors["code"] = ["Method code (1..100 characters) is required."];
        if (string.IsNullOrWhiteSpace(displayName) || displayName.Length > 200) errors["displayName"] = ["Display name (1..200 characters) is required."];
        if (errors.Count != 0) return Results.ValidationProblem(errors);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        if (!await ResidueReview.AuthorizeAsync(connection, transaction, actor, Permissions.ResiduePolicyManage, null, ct))
            return Results.Forbid();

        var existing = await ReadAllAsync(connection, transaction, false, ct);
        if (existing.Any(x => x.Id == request.Id || string.Equals(x.Code, code, StringComparison.OrdinalIgnoreCase)))
            return Results.Problem(statusCode: 409, title: "Analytical method ID or code already exists.",
                extensions: new Dictionary<string, object?> { ["code"] = "RESIDUE_PUBLICATION_CONFLICT" });

        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
        var item = new AnalyticalMethod(request.Id, code, displayName, true, actor, now);
        await using var cmd = new NpgsqlCommand("SELECT grainledger.catalog_create_analytical_method($1,$2)", connection, transaction);
        cmd.Parameters.AddWithValue(actor);
        cmd.Parameters.AddWithValue(NpgsqlDbType.Jsonb, JsonSerializer.Serialize(item));
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Results.Problem(statusCode: 409, title: "Analytical method ID or code already exists.",
                extensions: new Dictionary<string, object?> { ["code"] = "RESIDUE_PUBLICATION_CONFLICT" });
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return Results.Forbid();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InvalidParameterValue)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["method"] = ["Invalid analytical method payload."] });
        }
        return Results.Created($"/api/analytical-methods/{item.Id}", item);
    }

    private static async Task<IResult> SetStatusAsync(Guid id, SetAnalyticalMethodStatusRequest request, HttpContext http,
        AppDbContext db, CancellationToken ct)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return Results.Forbid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(714928352)", ct);
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var transaction = (NpgsqlTransaction)tx.GetDbTransaction();
        if (!await ResidueReview.AuthorizeAsync(connection, transaction, actor, Permissions.ResiduePolicyManage, null, ct))
            return Results.Forbid();

        await using var cmd = new NpgsqlCommand("SELECT grainledger.catalog_set_analytical_method_status($1,$2,$3)", connection, transaction);
        cmd.Parameters.AddWithValue(actor);
        cmd.Parameters.AddWithValue(id);
        cmd.Parameters.AddWithValue(request.IsActive);
        try
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException ex) when (ex.SqlState == "P0002")
        {
            return Results.NotFound();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            return Results.Forbid();
        }
        var updated = (await ReadAllAsync(connection, transaction, false, ct)).Single(x => x.Id == id);
        await tx.CommitAsync(ct);
        return Results.Ok(updated);
    }

    internal static async Task<bool> CanReadMethodsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid actor, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT u."Role", o."Kind"::text FROM grainledger.identity_users u
            JOIN grainledger.identity_organizations o ON o."Id" = u."OrganizationId"
            WHERE u."Id" = $1 AND u."IsActive"
            """, connection, transaction);
        command.Parameters.AddWithValue(actor);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || reader.IsDBNull(0) ||
            !Roles.All.TryGetValue(reader.GetString(0), out var role) ||
            !Enum.TryParse<OrganizationKind>(reader.GetString(1), out var kind) || role.OrganizationKind != kind)
            return false;
        return role.Permissions.Contains(Permissions.ResiduePolicyManage) ||
               role.Permissions.Contains(Permissions.ResidueEvaluate) ||
               role.Permissions.Contains(Permissions.LabWrite) ||
               role.Permissions.Contains(Permissions.LabRead);
    }

    internal static async Task<List<AnalyticalMethod>> ReadAllAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        bool activeOnly, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id, code, display_name, is_active, created_by, created_at
            FROM grainledger.catalog_analytical_methods
            WHERE ($1 = false OR is_active)
            ORDER BY code
            """, connection, transaction);
        command.Parameters.AddWithValue(activeOnly);
        var items = new List<AnalyticalMethod>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            items.Add(new AnalyticalMethod(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                reader.GetBoolean(3), reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetFieldValue<DateTimeOffset>(5)));
        return items;
    }
}
