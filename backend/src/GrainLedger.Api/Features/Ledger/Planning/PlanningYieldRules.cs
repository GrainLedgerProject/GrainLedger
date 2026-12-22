using System.Text.Json;
using System.Text.Json.Nodes;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using GrainLedger.Api.Configuration;

namespace GrainLedger.Api.Features.Ledger;

public sealed record PlanningYieldRule(Guid Id, Guid FacilityId, Guid CompatibilityPolicyId,
    int VersionNo, string OutputFraction, DateTimeOffset EffectiveFrom,
    DateTimeOffset? EffectiveTo, Guid EvidenceId, DateTimeOffset PublishedAt);

public sealed partial class LedgerService
{
    public async Task<JsonElement> PublishPlanningYieldRuleAsync(JsonObject request,
        CancellationToken ct = default)
    {
        if (request.ContainsKey("actorId") || request.ContainsKey("publishedBy"))
            throw new LedgerException(400, "Actor derives from authenticated identity");
        var actor = await ActorAsync(ct);
        await using var connection = await OpenAsync(ct);
        object? value;
        try { value = await ExecuteAsync(connection, null,
            "SELECT grainledger.ledger_publish_planning_yield_rule($1,$2)::text", ct, actor, request); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedFunction)
        { throw new LedgerException(503, "Planning yield rule schema or grant is not ready"); }
        return JsonSerializer.Deserialize<JsonElement>((string)value!);
    }

    public async Task<PlanningYieldRule?> ReadPlanningYieldRuleAsync(Guid ownerId,
        Guid facilityId, Guid compatibilityPolicyId, DateTimeOffset? at,
        CancellationToken ct = default)
    {
        if (ownerId == Guid.Empty || facilityId == Guid.Empty || compatibilityPolicyId == Guid.Empty)
            throw new LedgerException(400, "Owner, facility and compatibility policy are required");
        var actor = await ActorAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT grainledger.ledger_planning_yield_rule($1,$2,$3,$4,COALESCE($5,statement_timestamp()))::text",
            connection);
        command.Parameters.AddWithValue(actor);
        command.Parameters.AddWithValue(ownerId);
        command.Parameters.AddWithValue(facilityId);
        command.Parameters.AddWithValue(compatibilityPolicyId);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz,
            Value = at?.ToUniversalTime() ?? (object)DBNull.Value });
        object? value;
        try { value = await command.ExecuteScalarAsync(ct); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedFunction)
        { throw new LedgerException(503, "Planning yield rule schema or grant is not ready"); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        { throw new LedgerException(403, "Planning yield access denied"); }
        if (value is null or DBNull) return null;
        var rule = JsonSerializer.Deserialize<PlanningYieldRule>((string)value,
            JsonDefaults.Web)!;
        return rule with { OutputFraction = decimal.Parse(rule.OutputFraction,
            CultureInfo.InvariantCulture).ToString("0.############", CultureInfo.InvariantCulture) };
    }

    public async Task<Dictionary<Guid, PlanningYieldRule?>> ReadPlanningYieldRulesAsync(Guid ownerId,
        Guid facilityId, IReadOnlyList<Guid> compatibilityPolicyIds, DateTimeOffset? at,
        CancellationToken ct = default)
    {
        if (compatibilityPolicyIds.Count == 0) return [];
        if (ownerId == Guid.Empty || facilityId == Guid.Empty || compatibilityPolicyIds.Any(x => x == Guid.Empty))
            throw new LedgerException(400, "Owner, facility and compatibility policy are required");
        var ids = compatibilityPolicyIds.Distinct().ToArray();
        var actor = await ActorAsync(ct);
        await using var connection = await OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            """
            SELECT cid, grainledger.ledger_planning_yield_rule($1,$2,$3,cid,COALESCE($5,statement_timestamp()))::text
            FROM unnest($4::uuid[]) AS cid
            """,
            connection);
        command.Parameters.AddWithValue(actor);
        command.Parameters.AddWithValue(ownerId);
        command.Parameters.AddWithValue(facilityId);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Uuid, Value = ids });
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz,
            Value = at?.ToUniversalTime() ?? (object)DBNull.Value });
        var result = new Dictionary<Guid, PlanningYieldRule?>(ids.Length);
        try
        {
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var cid = reader.GetGuid(0);
                if (reader.IsDBNull(1))
                {
                    result[cid] = null;
                    continue;
                }
                var rule = JsonSerializer.Deserialize<PlanningYieldRule>(reader.GetString(1), JsonDefaults.Web)!;
                result[cid] = rule with { OutputFraction = decimal.Parse(rule.OutputFraction,
                    CultureInfo.InvariantCulture).ToString("0.############", CultureInfo.InvariantCulture) };
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedFunction)
        { throw new LedgerException(503, "Planning yield rule schema or grant is not ready"); }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        { throw new LedgerException(403, "Planning yield access denied"); }
        return result;
    }
}
