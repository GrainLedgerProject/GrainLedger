using System.Security.Claims;
using System.Security.Cryptography;
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using GrainLedger.Api.Features.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;

namespace GrainLedger.Api.Features.Ledger;

public sealed record LedgerEvidence(Guid Id, string FileName, string ContentType, byte[] Content, string Sha256);
public sealed record LedgerInventoryPosition(Guid LocationId, Guid FacilityId, decimal OnHandKg, decimal AvailableKg);
public sealed record LedgerInventoryLot(Guid LotId, string Code, Guid OwnerId, Guid CommodityId, string Stage,
    string ProductIdentity, IReadOnlyList<string> Restrictions, IReadOnlyList<LedgerInventoryPosition> Positions);
public sealed record LedgerInventoryScope(Guid OwnerId, Guid FacilityId, int TotalLots,
    IReadOnlyList<LedgerInventoryLot> Lots);
public sealed class LedgerException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed partial class LedgerService(NpgsqlDataSource dataSource, IHttpContextAccessor accessor, ICurrentAccess access)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public async Task<Guid> ActorAsync(CancellationToken ct = default)
    {
        var actor = await access.GetActiveActorAsync(ct);
        if (actor is null || actor.Role is null)
            throw new LedgerException(403, "Active persisted actor required");
        return actor.Id;
    }
    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = await dataSource.OpenConnectionAsync(ct);
        return connection;
    }
    private static async Task<object?> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, CancellationToken ct, params object?[] values)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values)
        {
            if (value is JsonNode node) command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = node.ToJsonString(JsonOptions) });
            else if (value is JsonElement element) command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = element.GetRawText() });
            else command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }
        try { return await command.ExecuteScalarAsync(ct); }
        catch (PostgresException ex) when (ex.SqlState is "23514" or "23505" or "23503" or "23502" or "42501" or "40001" or "P0002" or "22P02" or "22003" or "22023" or "22007" or "22008")
        { throw new LedgerException(ex.SqlState == "42501" ? 403 : ex.SqlState == "23502" || ex.SqlState.StartsWith("22", StringComparison.Ordinal) ? 400 : 409, ex.MessageText); }
    }
    public async Task<JsonElement> CommandAsync(string action, JsonObject payload, CancellationToken ct = default)
    {
        var actor = await ActorAsync(ct);
        if (payload.ContainsKey("confirmedBy") || payload.ContainsKey("actorId") || payload.ContainsKey("confirmed_by")) throw new LedgerException(400, "Actor and confirmer derive from authenticated identity");
        await using var connection = await OpenAsync(ct);
        var value = await ExecuteAsync(connection, null, "SELECT grainledger.ledger_command($1,$2,$3)::text", ct, actor, action, payload);
        return JsonSerializer.Deserialize<JsonElement>((string)value!);
    }
    public async Task<JsonElement> ReadAsync(string action, JsonObject payload, CancellationToken ct = default)
    {
        if (accessor.HttpContext?.User.Identity?.IsAuthenticated != true || !Guid.TryParse(accessor.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor))
            throw new LedgerException(403, "Active persisted actor required");
        // ponytail: grainledger.ledger_read validates persisted active role and scope in the same database round trip.
        await using var connection = await OpenAsync(ct);
        var value = await ExecuteAsync(connection, null, "SELECT grainledger.ledger_read($1,$2,$3)::text", ct, actor, action, payload);
        return JsonSerializer.Deserialize<JsonElement>((string)value!);
    }

    public async Task<JsonElement> LocationStockAsync(Guid locationId, JsonObject query, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        await using var connection = await OpenAsync(ct);
        var result = await ExecuteAsync(connection, null, "SELECT grainledger.ledger_location_stock($1,$2,$3)::text", ct, actor, locationId, query);
        return JsonSerializer.Deserialize<JsonElement>((string)result!);
    }

    public async Task<JsonElement> BusinessHistoryAsync(JsonObject query, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        await using var connection = await OpenAsync(ct);
        var result = await ExecuteAsync(connection, null, "SELECT grainledger.ledger_business_history($1,$2)::text", ct, actor, query);
        return JsonSerializer.Deserialize<JsonElement>((string)result!);
    }

    // Planning must inspect the whole owner/facility scope from one MVCC view.
    // This is stock inventory, not a compliance-qualified candidate set or reservation.
    public async Task<LedgerInventoryScope> ReadInventoryScopeAsync(Guid ownerId, Guid facilityId,
        CancellationToken ct = default)
    {
        if (ownerId == Guid.Empty || facilityId == Guid.Empty)
            throw new LedgerException(400, "Owner and facility are required");
        var actor = await ActorAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
            await readOnly.ExecuteNonQueryAsync(ct);

        const int pageSize = 100;
        const int maxLots = 10000;
        var lots = new List<LedgerInventoryLot>();
        var page = 1;
        var total = 0;
        while (true)
        {
            var payload = new JsonObject
            {
                ["ownerId"] = ownerId.ToString(), ["facilityId"] = facilityId.ToString(),
                ["page"] = page, ["pageSize"] = pageSize, ["sortBy"] = "code", ["sortDirection"] = "asc"
            };
            var value = await ExecuteAsync(connection, transaction, "SELECT grainledger.ledger_read($1,$2,$3)::text", ct,
                actor, "lots", payload);
            var result = JsonSerializer.Deserialize<JsonElement>((string)value!);
            total = result.GetProperty("totalCount").GetInt32();
            if (total > maxLots)
                throw new LedgerException(409, "Planning inventory exceeds the 10000-lot scan limit; narrow the facility scope");
            foreach (var lot in result.GetProperty("items").EnumerateArray())
            {
                if (lot.GetProperty("ownerId").GetGuid() != ownerId)
                    throw new InvalidOperationException("Ledger returned stock outside the requested owner.");
                var positions = lot.GetProperty("positions").EnumerateArray()
                    .Where(x => x.GetProperty("facilityId").GetGuid() == facilityId)
                    .Select(x => new LedgerInventoryPosition(x.GetProperty("locationId").GetGuid(), facilityId,
                        decimal.Parse(x.GetProperty("quantityKg").GetString()!, CultureInfo.InvariantCulture),
                        decimal.Parse(x.GetProperty("availableKg").GetString()!, CultureInfo.InvariantCulture)))
                    .ToArray();
                lots.Add(new LedgerInventoryLot(lot.GetProperty("id").GetGuid(), lot.GetProperty("code").GetString()!,
                    ownerId, lot.GetProperty("commodityId").GetGuid(), lot.GetProperty("stage").GetString()!,
                    lot.GetProperty("productIdentity").GetString()!,
                    lot.GetProperty("restrictions").EnumerateArray().Select(x => x.GetString()!).ToArray(), positions));
            }
            if (!result.GetProperty("hasMore").GetBoolean()) break;
            page++;
        }
        if (lots.Count != total)
            throw new InvalidOperationException("Planning inventory scan did not return the complete scope.");
        await transaction.CommitAsync(ct);
        return new LedgerInventoryScope(ownerId, facilityId, total, lots);
    }
    public async Task<JsonElement> ReceivingAsync(string action, JsonObject payload, CancellationToken ct = default)
    {
        var actor = await ActorAsync(ct);
        await using var connection = await OpenAsync(ct);
        object? value;
        if (action == "detail")
            value = await ExecuteAsync(connection, null, "SELECT grainledger.ledger_receiving_detail($1,$2)::text", ct, actor, payload["id"]!.GetValue<Guid>());
        else
        {
            var id = payload["id"]!.GetValue<Guid>();
            payload.Remove("id");
            value = await ExecuteAsync(connection, null, "SELECT grainledger.ledger_arrival_command($1,$2,$3,$4)::text", ct, actor, id, action, payload);
        }
        return JsonSerializer.Deserialize<JsonElement>((string)value!);
    }
    public async Task<JsonElement> ReceivingThresholdAsync(bool command, string action, JsonObject payload, CancellationToken ct = default)
    {
        var actor = await ActorAsync(ct);
        await using var connection = await OpenAsync(ct);
        var routine = command ? "grainledger.ledger_receiving_threshold_command" : "grainledger.ledger_receiving_threshold_read";
        var value = await ExecuteAsync(connection, null, $"SELECT {routine}($1,$2,$3)::text", ct, actor, action, payload);
        return JsonSerializer.Deserialize<JsonElement>((string)value!);
    }
    public async Task<JsonElement> ByproductVarietyPolicyAsync(string action, JsonObject payload, CancellationToken ct = default)
    {
        var actor = await ActorAsync(ct);
        await using var connection = await OpenAsync(ct);
        var value = await ExecuteAsync(connection, null, "SELECT grainledger.ledger_byproduct_variety_policy($1,$2,$3)::text", ct, actor, action, payload);
        return JsonSerializer.Deserialize<JsonElement>((string)value!);
    }
    public async Task<bool> CanAccessEvidenceAsync(Guid evidenceId, Guid ownerId, Guid facilityId, CancellationToken ct = default)
    {
        await using var connection = await OpenAsync(ct);
        return Equals(await ExecuteAsync(connection, null, "SELECT EXISTS(SELECT 1 FROM grainledger.ledger_evidence WHERE id=$2 AND owner_id=$3 AND facility_id=$4 AND (grainledger.ledger_own($1,owner_id) OR grainledger.ledger_role($1)='Administrator' OR grainledger.ledger_role($1)='MillManager' AND grainledger.ledger_assigned($1,facility_id) OR actor_id=$1 AND grainledger.ledger_assigned($1,facility_id)))", ct, await ActorAsync(ct), evidenceId, ownerId, facilityId), true);
    }
    public async Task<Guid> StoreEvidenceAsync(Guid id, Guid ownerId, Guid facilityId, string fileName, string contentType, byte[] content, CancellationToken ct = default)
    {
        if (content.Length is 0 or > 10485760 || string.IsNullOrWhiteSpace(fileName) || fileName.Length > 255 || string.IsNullOrWhiteSpace(contentType) || contentType.Length > 120) throw new LedgerException(400, "Evidence requires file name, content type and 1–10485760 bytes");
        await CommandAsync("evidence", new JsonObject { ["id"] = id, ["ownerId"] = ownerId, ["facilityId"] = facilityId, ["fileName"] = fileName, ["contentType"] = contentType, ["contentBase64"] = Convert.ToBase64String(content), ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(content)) }, ct);
        return id;
    }
    public async Task<LedgerEvidence> ReadEvidenceAsync(Guid id, CancellationToken ct = default)
    {
        var actor = await ActorAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var command = new NpgsqlCommand("""
            SELECT file_name, content_type, content, sha256
            FROM grainledger.ledger_evidence
            WHERE id = $2
              AND (grainledger.ledger_own($1, owner_id)
                OR grainledger.ledger_role($1) = 'Administrator'
                OR grainledger.ledger_role($1) = 'MillManager' AND grainledger.ledger_assigned($1, facility_id)
                OR actor_id = $1 AND grainledger.ledger_assigned($1, facility_id))
            """, connection);
        command.Parameters.AddWithValue(actor);
        command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) throw new LedgerException(403, "Evidence access denied");
        return new LedgerEvidence(id, reader.GetString(0), reader.GetString(1), reader.GetFieldValue<byte[]>(2), reader.GetString(3));
    }
}
