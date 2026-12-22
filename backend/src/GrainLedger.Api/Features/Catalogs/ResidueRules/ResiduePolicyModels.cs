using System.Globalization;
using System.Numerics;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using GrainLedger.Api.Features.Identity;
using Microsoft.AspNetCore.Http;
using Npgsql;
using NpgsqlTypes;

namespace GrainLedger.Api.Features.Catalogs;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResidueProcessStep(Guid Id, string Process, string InputStage, string OutputStage,
    string OutputFraction, string Conditions, string FactorLower, string FactorUpper,
    string FactorSemantics, string? AnchorStage, [property: JsonRequired] bool HomogeneousMixing);

public sealed record AnalyticalMethod(Guid Id, string Code, string DisplayName, bool IsActive,
    Guid? CreatedBy = null, DateTimeOffset CreatedAt = default);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateAnalyticalMethodRequest(Guid Id, string Code, string DisplayName);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetAnalyticalMethodStatusRequest([property: JsonRequired] bool IsActive);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResidueMethodPolicyVersion(Guid Id, Guid MethodId, string MethodCode, int VersionNo,
    Guid? SupersedesId, string? NumericInterpretationKind, string? RelativeUncertaintyPercent,
    [property: JsonRequired] bool RelativeUncertaintyAtZero, [property: JsonRequired] bool BelowLimit,
    string? NdThresholdKind, DateTimeOffset EffectiveFrom, DateTimeOffset? EffectiveTo,
    string? EvidenceRef = null, string? Note = null, Guid? PublishedBy = null, DateTimeOffset? PublishedAt = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResidueMassDefaultVersion(Guid Id, Guid CommodityId, int VersionNo, Guid? SupersedesId,
    [property: JsonRequired] IReadOnlyList<ResidueProcessStep> Steps,
    DateTimeOffset EffectiveFrom, DateTimeOffset? EffectiveTo,
    string? EvidenceRef = null, string? Note = null, Guid? PublishedBy = null, DateTimeOffset? PublishedAt = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResidueSubstanceFactorVersion(Guid Id, Guid? CompanyId, Guid CommodityId, Guid SubstanceId,
    int VersionNo, Guid? SupersedesId, string ResidueDefinition, string Unit,
    [property: JsonRequired] int DecimalPlaces,
    [property: JsonRequired] IReadOnlyList<ResidueProcessStep> Steps,
    [property: JsonRequired] IReadOnlyList<ResidueProcessStep> MassOverrides,
    [property: JsonRequired] bool AsReceivedConfirmed,
    DateTimeOffset EffectiveFrom, DateTimeOffset? EffectiveTo,
    string? EvidenceRef = null, string? Note = null,
    string? ApplicabilityStatement = null, string? ReviewedBy = null, string? ReviewAuthority = null,
    DateTimeOffset? ReviewedAt = null, Guid? PublishedBy = null, DateTimeOffset? PublishedAt = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResiduePackVersion(Guid Id, string Code, Guid CommodityId, int VersionNo, Guid? SupersedesId,
    Guid MassDefaultVersionId,
    [property: JsonRequired] IReadOnlyList<Guid> MethodPolicyVersionIds,
    [property: JsonRequired] IReadOnlyList<Guid> FactorVersionIds,
    [property: JsonRequired] bool AsReceivedConfirmed,
    DateTimeOffset EffectiveFrom, DateTimeOffset? EffectiveTo,
    string EvidenceRef, string ApplicabilityStatement, string ReviewedBy, string ReviewAuthority,
    DateTimeOffset ReviewedAt, Guid? PublishedBy = null, DateTimeOffset? PublishedAt = null);

public sealed record ResiduePackDetail(Guid Id, string Code, Guid CommodityId, int VersionNo, Guid? SupersedesId,
    Guid MassDefaultVersionId, IReadOnlyList<Guid> MethodPolicyVersionIds, IReadOnlyList<Guid> FactorVersionIds,
    bool AsReceivedConfirmed, DateTimeOffset EffectiveFrom, DateTimeOffset? EffectiveTo,
    string EvidenceRef, string ApplicabilityStatement, string ReviewedBy, string ReviewAuthority,
    DateTimeOffset ReviewedAt, Guid? PublishedBy, DateTimeOffset? PublishedAt,
    ResidueMassDefaultVersion? MassDefault,
    IReadOnlyList<ResidueMethodPolicyVersion> MethodPolicies,
    IReadOnlyList<ResidueSubstanceFactorVersion> Factors);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ResiduePackAdoptionVersion(Guid Id, Guid CompanyId, string PackCode, Guid PackVersionId,
    int VersionNo, Guid? SupersedesId,
    [property: JsonRequired] IReadOnlyList<Guid> OverrideFactorVersionIds,
    DateTimeOffset EffectiveFrom, DateTimeOffset? EffectiveTo,
    string EvidenceRef, string ApplicabilityStatement, string ReviewedBy, string ReviewAuthority,
    DateTimeOffset ReviewedAt, Guid? PublishedBy = null, DateTimeOffset? PublishedAt = null);

public sealed record ResiduePackAdoptionDetail(Guid Id, Guid CompanyId, string PackCode, Guid PackVersionId,
    int VersionNo, Guid? SupersedesId, IReadOnlyList<Guid> OverrideFactorVersionIds,
    DateTimeOffset EffectiveFrom, DateTimeOffset? EffectiveTo,
    string EvidenceRef, string ApplicabilityStatement, string ReviewedBy, string ReviewAuthority,
    DateTimeOffset ReviewedAt, Guid? PublishedBy, DateTimeOffset? PublishedAt,
    ResiduePackDetail? Pack,
    IReadOnlyList<ResidueSubstanceFactorVersion> Overrides);

public sealed record ResiduePolicySnapshot(
    IReadOnlyList<ResiduePackAdoptionVersion> Adoptions,
    IReadOnlyList<ResiduePackVersion> Packs,
    IReadOnlyList<ResidueMassDefaultVersion> MassDefaults,
    IReadOnlyList<ResidueMethodPolicyVersion> MethodPolicies,
    IReadOnlyDictionary<Guid, bool> MethodActiveById,
    IReadOnlyList<ResidueSubstanceFactorVersion> Factors);

public sealed class ResiduePolicyReader
{
    public async Task<ResiduePolicySnapshot> ReadAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid companyId, IReadOnlyCollection<Guid> substanceIds,
        DateTimeOffset snapshotAt, CancellationToken ct)
    {
        var adoptions = new List<ResiduePackAdoptionVersion>();
        await using (var command = new NpgsqlCommand("""
            SELECT a.payload::text
            FROM grainledger.catalog_residue_pack_adoptions a
            WHERE a.company_id = $1 AND a.published_at <= $2 AND a.effective_from <= $2
            ORDER BY a.pack_code, a.version_no
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(companyId);
            command.Parameters.AddWithValue(snapshotAt);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                adoptions.Add(JsonSerializer.Deserialize<ResiduePackAdoptionVersion>(reader.GetString(0))!);
        }

        if (adoptions.Count == 0)
            return new ResiduePolicySnapshot([], [], [], [], new Dictionary<Guid, bool>(), []);

        var packIds = adoptions.Select(x => x.PackVersionId).Distinct().ToArray();
        var packs = new List<ResiduePackVersion>();
        await using (var command = new NpgsqlCommand("""
            SELECT p.payload::text
            FROM grainledger.catalog_residue_pack_versions p
            WHERE p.id = ANY($1) AND p.published_at <= $2
            ORDER BY p.code, p.version_no
            """, connection, transaction))
        {
            command.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Uuid, packIds);
            command.Parameters.AddWithValue(snapshotAt);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                packs.Add(JsonSerializer.Deserialize<ResiduePackVersion>(reader.GetString(0))!);
        }

        var massDefaultIds = packs.Select(x => x.MassDefaultVersionId).Distinct().ToArray();
        var massDefaults = new List<ResidueMassDefaultVersion>();
        if (massDefaultIds.Length > 0)
        {
            await using var command = new NpgsqlCommand("""
                SELECT m.payload::text
                FROM grainledger.catalog_residue_mass_default_versions m
                WHERE m.id = ANY($1) AND m.published_at <= $2
                """, connection, transaction);
            command.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Uuid, massDefaultIds);
            command.Parameters.AddWithValue(snapshotAt);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                massDefaults.Add(JsonSerializer.Deserialize<ResidueMassDefaultVersion>(reader.GetString(0))!);
        }

        var methodPolicyIds = packs.SelectMany(x => x.MethodPolicyVersionIds).Distinct().ToArray();
        var methodPolicies = new List<ResidueMethodPolicyVersion>();
        var methodActiveById = new Dictionary<Guid, bool>();
        if (methodPolicyIds.Length > 0)
        {
            await using var command = new NpgsqlCommand("""
                SELECT mp.payload::text, am.id, am.is_active
                FROM grainledger.catalog_residue_method_policy_versions mp
                JOIN grainledger.catalog_analytical_methods am ON am.id = mp.method_id
                WHERE mp.id = ANY($1) AND mp.published_at <= $2
                """, connection, transaction);
            command.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Uuid, methodPolicyIds);
            command.Parameters.AddWithValue(snapshotAt);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                methodPolicies.Add(JsonSerializer.Deserialize<ResidueMethodPolicyVersion>(reader.GetString(0))!);
                methodActiveById[reader.GetGuid(1)] = reader.GetBoolean(2);
            }
        }

        var factorIds = packs.SelectMany(x => x.FactorVersionIds)
            .Concat(adoptions.SelectMany(x => x.OverrideFactorVersionIds))
            .Distinct()
            .ToArray();
        var factors = new List<ResidueSubstanceFactorVersion>();
        if (factorIds.Length > 0 && substanceIds.Count > 0)
        {
            await using var command = new NpgsqlCommand("""
                SELECT f.payload::text
                FROM grainledger.catalog_residue_factor_versions f
                WHERE f.id = ANY($1) AND f.substance_id = ANY($2) AND f.published_at <= $3
                """, connection, transaction);
            command.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Uuid, factorIds);
            command.Parameters.AddWithValue(NpgsqlDbType.Array | NpgsqlDbType.Uuid, substanceIds.ToArray());
            command.Parameters.AddWithValue(snapshotAt);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                factors.Add(JsonSerializer.Deserialize<ResidueSubstanceFactorVersion>(reader.GetString(0))!);
        }

        return new ResiduePolicySnapshot(adoptions, packs, massDefaults, methodPolicies, methodActiveById, factors);
    }
}

public static class ResidueReview
{
    private static readonly Regex NumberPattern = new(@"\A[0-9]{1,24}(\.[0-9]{1,18})?\z", RegexOptions.CultureInvariant);
    private static readonly BigInteger Scale = BigInteger.Pow(10, 18);

    public static bool Number(string? value) => value is not null && NumberPattern.IsMatch(value);
    public static bool PositiveNumber(string? value) => Number(value) && value!.Any(x => x is >= '1' and <= '9');
    public static bool Interval(string? lower, string? upper) => Number(lower) && Number(upper) &&
        ScaledValue(lower!) <= ScaledValue(upper!);
    public static bool IsUnitFactor(string? lower, string? upper) =>
        Number(lower) && Number(upper) && ScaledValue(lower!) == Scale && ScaledValue(upper!) == Scale;

    private static BigInteger ScaledValue(string value)
    {
        var dot = value.IndexOf('.');
        if (dot < 0) return BigInteger.Parse(value, CultureInfo.InvariantCulture) * Scale;
        var whole = BigInteger.Parse(value.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture);
        var fraction = BigInteger.Parse(value.AsSpan(dot + 1), NumberStyles.None, CultureInfo.InvariantCulture);
        return whole * Scale + fraction * BigInteger.Pow(10, 18 - (value.Length - dot - 1));
    }

    public static Dictionary<string, string[]> Validate(Guid id, DateTimeOffset from, DateTimeOffset? to,
        string? evidence, string? applicability, string? reviewer, string? authority, DateTimeOffset? reviewedAt, DateTimeOffset now)
    {
        var errors = new Dictionary<string, string[]>();
        if (id == Guid.Empty) errors["id"] = ["Nonempty immutable version ID required."];
        if (from == default || to <= from) errors["effectiveFrom"] = ["Explicit effective interval required; end must follow start."];
        if (new[] { evidence, applicability, reviewer, authority }.Any(x => string.IsNullOrWhiteSpace(x) || x!.Length > 4000))
            errors["review"] = ["Evidence reference, applicability statement, reviewer and authority required (maximum 4000 characters each). Publication is not scientific approval by application role alone."];
        if (reviewedAt is null || reviewedAt == default || reviewedAt > now)
            errors["reviewedAt"] = ["Completed domain review time required."];
        return errors;
    }

    public static Dictionary<string, string[]> ValidateLightweight(Guid id, DateTimeOffset from, DateTimeOffset? to,
        string? evidenceRef, string? note)
    {
        var errors = new Dictionary<string, string[]>();
        if (id == Guid.Empty) errors["id"] = ["Nonempty immutable version ID required."];
        if (from == default || to <= from) errors["effectiveFrom"] = ["Explicit effective interval required; end must follow start."];
        if (evidenceRef is { Length: > 4000 }) errors["evidenceRef"] = ["Evidence reference must not exceed 4000 characters."];
        if (note is { Length: > 4000 }) errors["note"] = ["Note must not exceed 4000 characters."];
        return errors;
    }

    public static void ValidateSteps(IReadOnlyList<ResidueProcessStep>? steps, string field,
        bool chemicalOnly, bool massOnly, bool requireUnitFactor, Dictionary<string, string[]> errors)
    {
        if (steps is null)
        {
            errors[field] = ["Steps array is required."];
            return;
        }
        var ids = new HashSet<Guid>();
        var paths = new Dictionary<(string, string, string, string), HashSet<string>>();
        foreach (var step in steps)
        {
            if (step is null)
            {
                errors[field] = ["Processing steps cannot be null."];
                return;
            }
            var validPath = chemicalOnly ? SupportedChemicalPath(step)
                : massOnly ? SupportedMassPath(step)
                : SupportedChemicalPath(step) || SupportedMassPath(step);
            if (step.Id == Guid.Empty || !ids.Add(step.Id) || !validPath ||
                string.IsNullOrWhiteSpace(step.Conditions) ||
                !Interval(step.FactorLower, step.FactorUpper) ||
                (requireUnitFactor && (!IsUnitFactor(step.FactorLower, step.FactorUpper) || step.FactorSemantics != "STEP_CONCENTRATION")) ||
                step.FactorSemantics is not ("STEP_CONCENTRATION" or "CUMULATIVE_CONCENTRATION") ||
                (step.FactorSemantics == "STEP_CONCENTRATION" ? step.AnchorStage is not null : !SupportedAnchor(step)))
            {
                errors[field] = [requireUnitFactor
                    ? "Each mass-conservation step requires a unique ID, supported mass path, unit factor 1, STEP_CONCENTRATION semantics and reviewed conditions."
                    : "Each step requires a unique ID, supported path and anchor, reviewed conditions and valid exact factor interval."];
                return;
            }
            var key = (step.Process, step.InputStage, step.OutputStage, step.OutputFraction);
            if (!paths.TryGetValue(key, out var conditions))
                paths[key] = conditions = new HashSet<string>(StringComparer.Ordinal);
            if (!conditions.Add(step.Conditions) || (conditions.Count > 1 && conditions.Contains("UNCONDITIONAL")))
            {
                errors[field] = ["Processing rows must not overlap for the same physical path."];
                return;
            }
        }
    }

    public static bool SupportedChemicalPath(ResidueProcessStep step) => step.Process switch
    {
        "DRYING" => step.InputStage == "RAW_PADDY" && step.OutputStage == "DRIED_PADDY" && step.OutputFraction == "DRIED_PADDY",
        "MILLING" => step.InputStage == "DRIED_PADDY" && step.OutputStage == step.OutputFraction &&
            step.OutputStage is "HEAD_RICE" or "BROKEN_RICE" or "BRAN" or "HUSK",
        _ => false
    };

    public static bool SupportedMassPath(ResidueProcessStep step)
    {
        var rice = step.InputStage is "HEAD_RICE" or "BROKEN_RICE" or "BLENDED_RICE";
        var material = step.InputStage is "RAW_PADDY" or "DRIED_PADDY" or "HEAD_RICE" or "BROKEN_RICE" or "BRAN" or "HUSK" or "BLENDED_RICE";
        return step.Process switch
        {
            "BLENDING" => rice && step.OutputStage == "BLENDED_RICE" && step.OutputFraction == "BLENDED_RICE",
            "BAGGING" => rice && step.OutputStage == "BAGGED_RICE" && step.OutputFraction == step.InputStage,
            "MERGE" or "CUSTODY_INGRESS" or "CUSTODY_WITHDRAW" => step.InputStage == step.OutputStage &&
                (material && step.OutputFraction == step.InputStage || step.InputStage == "BAGGED_RICE" &&
                    step.OutputFraction is "HEAD_RICE" or "BROKEN_RICE" or "BLENDED_RICE"),
            _ => false
        };
    }

    public static bool SupportedAnchor(ResidueProcessStep step) => step.AnchorStage switch
    {
        "RAW_PADDY" => true,
        "DRIED_PADDY" => step.InputStage is not "RAW_PADDY",
        "HEAD_RICE" or "BROKEN_RICE" => step.AnchorStage == step.InputStage || step.InputStage is "BLENDED_RICE" or "BAGGED_RICE",
        "BRAN" or "HUSK" => step.AnchorStage == step.InputStage,
        "BLENDED_RICE" => step.InputStage is "BLENDED_RICE" or "BAGGED_RICE",
        "BAGGED_RICE" => step.InputStage == "BAGGED_RICE",
        _ => false
    };

    internal static async Task<(bool Allowed, Guid? CompanyId)> ReadScopeAsync(HttpContext http,
        NpgsqlConnection connection, NpgsqlTransaction? transaction, CancellationToken ct)
    {
        if (!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor)) return (false, null);
        await using var command = new NpgsqlCommand("""
            SELECT u."Role", u."OrganizationId", o."Kind"::text FROM grainledger.identity_users u
            JOIN grainledger.identity_organizations o ON o."Id" = u."OrganizationId"
            WHERE u."Id" = $1 AND u."IsActive"
            """, connection, transaction);
        command.Parameters.AddWithValue(actor);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || reader.IsDBNull(0) ||
            !Roles.All.TryGetValue(reader.GetString(0), out var role) ||
            !Enum.TryParse<OrganizationKind>(reader.GetString(2), out var kind) || role.OrganizationKind != kind ||
            (!role.Permissions.Contains(Permissions.ResiduePolicyManage) && !role.Permissions.Contains(Permissions.ResidueEvaluate)))
            return (false, null);
        Guid? companyId = kind == OrganizationKind.Customer ? reader.GetGuid(1) : null;
        if (http.Request.Query.TryGetValue("companyId", out var requested) &&
            (requested.Count != 1 || !Guid.TryParse(requested[0], out var supplied) || companyId != supplied))
            return (false, null);
        return (true, companyId);
    }

    public static async Task<bool> AuthorizeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid actor, string permission, Guid? companyId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT u."Role", o."Kind"::text FROM grainledger.identity_users u
            JOIN grainledger.identity_organizations o ON o."Id" = u."OrganizationId"
            WHERE u."Id" = $1 AND u."IsActive" AND ($2::uuid IS NULL OR u."OrganizationId" = $2)
            """, connection, transaction);
        command.Parameters.AddWithValue(actor);
        command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Uuid, Value = (object?)companyId ?? DBNull.Value });
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) && !reader.IsDBNull(0) && Roles.All.TryGetValue(reader.GetString(0), out var role) &&
            Enum.TryParse<OrganizationKind>(reader.GetString(1), out var kind) && role.OrganizationKind == kind && role.Permissions.Contains(permission);
    }
}
