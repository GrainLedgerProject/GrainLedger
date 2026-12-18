using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit;
using static GrainLedger.Api.IntegrationTests.LedgerScenario;
using static GrainLedger.Api.IntegrationTests.LabReportTests;

namespace GrainLedger.Api.IntegrationTests;

// Explicitly synthetic inputs, never scientific approvals or production seeds.
internal sealed class ResidueScenario(LedgerScenario ledger)
{
    public LedgerScenario Ledger { get; } = ledger;
    public Guid SubstanceId { get; private set; }
    public Guid OtherSubstanceId { get; private set; }
    public string? ProfileCode { get; set; }
    public Guid? PackId { get; private set; }
    public int PackVersionNo { get; private set; }
    public Guid? AdoptionId { get; private set; }
    public int AdoptionVersionNo { get; private set; }
    public Guid? MassDefaultId { get; private set; }
    public int MassDefaultVersionNo { get; private set; }
    public Guid? FactorId { get; private set; }
    public int FactorVersionNo { get; private set; }
    public Dictionary<Guid, (Guid Id, int VersionNo)> MassDefaultsByCommodity { get; } = [];
    public Dictionary<(Guid CommodityId, Guid SubstanceId), (Guid Id, int VersionNo)> FactorsByScope { get; } = [];
    public Dictionary<string, (Guid Id, int VersionNo)> MethodPoliciesByCode { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Guid> MethodsByCode { get; } = new(StringComparer.Ordinal);
    public const string Review = "SYNTHETIC TEST ONLY; isolated regression fixture, not operational scientific approval.";
    public const string DefaultMethod = "LC-MS/MS";

    public static async Task<ResidueScenario> CreateAsync(LedgerScenario ledger)
    {
        var scenario = new ResidueScenario(ledger);
        foreach (var other in new[] { false, true })
        {
            var substance = await SendAsync(ledger.Admin, HttpMethod.Post, "/api/active-substances", new
            {
                code = $"RES{Guid.NewGuid():N}", name = $"SYNTHETIC residue {(other ? "panel gap" : "analyte")}"
            });
            if (other) scenario.OtherSubstanceId = substance.GetProperty("id").GetGuid();
            else scenario.SubstanceId = substance.GetProperty("id").GetGuid();
        }
        var methods = await GetAsync(ledger.Admin, "/api/analytical-methods");
        foreach (var m in methods.GetProperty("items").EnumerateArray())
            scenario.MethodsByCode[m.GetProperty("code").GetString()!] = m.GetProperty("id").GetGuid();
        var massDefaults = await GetAsync(ledger.Admin, "/api/residue-mass-defaults");
        foreach (var md in massDefaults.GetProperty("items").EnumerateArray())
        {
            var cid = md.GetProperty("commodityId").GetGuid();
            var v = md.GetProperty("versionNo").GetInt32();
            if (!scenario.MassDefaultsByCommodity.TryGetValue(cid, out var cur) || v > cur.VersionNo)
                scenario.MassDefaultsByCommodity[cid] = (md.GetProperty("id").GetGuid(), v);
        }
        var methodPolicies = await GetAsync(ledger.Admin, "/api/residue-method-policies");
        foreach (var mp in methodPolicies.GetProperty("items").EnumerateArray())
        {
            var code = mp.GetProperty("methodCode").GetString()!;
            var v = mp.GetProperty("versionNo").GetInt32();
            if (!scenario.MethodPoliciesByCode.TryGetValue(code, out var cur) || v > cur.VersionNo)
                scenario.MethodPoliciesByCode[code] = (mp.GetProperty("id").GetGuid(), v);
        }
        return scenario;
    }

    public async Task<Guid> EnsureMethodAsync(string code = DefaultMethod, string? displayName = null)
    {
        if (MethodsByCode.TryGetValue(code, out var existing)) return existing;
        var id = Guid.NewGuid();
        await SendAsync(Ledger.Admin, HttpMethod.Post, "/api/analytical-methods", new
        {
            id, code, displayName = displayName ?? $"Synthetic {code}"
        });
        MethodsByCode[code] = id;
        return id;
    }

    public object Result(string? value = "0.15", string? uncertainty = "±0.05", string kind = "NUMERIC",
        string unit = "mg/kg", string? lod = "0.01", string? loq = "0.02", Guid? substanceId = null,
        string method = DefaultMethod) => new
    {
        testLabel = "SYNTHETIC residue analyte", substanceId = substanceId ?? SubstanceId,
        originalResultText = kind == "NOT_DETECTED" ? "ND" : kind == "BELOW_LIMIT" ? $"<{value}" : value ?? "Unknown",
        resultKind = kind, numericValue = value, unit, lod, loq,
        method, uncertainty, reference = Review
    };

    public async Task<(Guid ReportId, JsonElement Report)> ReportAsync(SampleIdentity sample, object[]? results = null,
        bool confirm = true, string kind = "FINAL", Guid? relatedReportId = null)
    {
        var request = ReportRequest([ResultSet(sample, results ?? [Result()])], kind, relatedReportId,
            relatedReportId is null ? null : Review);
        var reportId = EntityId(request);
        await SendAsync(Ledger.Customer, HttpMethod.Post, "/api/lab-reports", request);
        var report = await GetAsync(Ledger.Customer, $"/api/lab-reports/{reportId}");
        if (confirm)
        {
            await SendAsync(Ledger.Customer, HttpMethod.Post, $"/api/lab-reports/{reportId}/confirm", ConfirmRequest(report, sample));
            report = await GetAsync(Ledger.Customer, $"/api/lab-reports/{reportId}");
        }
        return (reportId, report);
    }

    public Task<JsonElement> EvaluateAsync(Guid lotId, Guid? evaluationId = null, Guid[]? substances = null, HttpClient? client = null) =>
        SendAsync(client ?? Ledger.Customer, HttpMethod.Post, $"/api/ledger/lots/{lotId}/residue-evaluations",
            new { id = evaluationId ?? Guid.NewGuid(), substanceIds = substances ?? [SubstanceId] });

    public static JsonElement ResultOf(JsonElement evaluation, Guid substanceId) =>
        evaluation.GetProperty("results").EnumerateArray().Single(x => x.GetProperty("substanceId").GetGuid() == substanceId);

    public static void Complete(JsonElement result, decimal lower, decimal upper)
    {
        Assert.Equal("COMPLETE", result.GetProperty("status").GetString());
        Assert.Equal(lower, Decimal(result.GetProperty("lower")));
        Assert.Equal(upper, Decimal(result.GetProperty("upper")));
        Assert.Empty(result.GetProperty("reasons").EnumerateArray());
    }

    public static void Unresolved(JsonElement result)
    {
        Assert.Equal("UNRESOLVED", result.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("lower").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("upper").ValueKind);
        Assert.NotEmpty(result.GetProperty("reasons").EnumerateArray());
    }

    public JsonObject RuleBody(string interpretation = "NUMERIC_ABSOLUTE_UNCERTAINTY", string? ndThreshold = null,
        Guid? supersedesId = null, int version = 1, string? code = null) =>
        JsonSerializer.SerializeToNode(new
        {
            id = Guid.NewGuid(), code = code ?? $"SYNTHETIC-{Guid.NewGuid():N}", versionNo = version,
            kind = "FLOW", schemaVersion = 3, commodityId = (Guid?)Ledger.CatalogCommodityId, substanceId = SubstanceId,
            residueDefinition = "SYNTHETIC_ANALYTE", unit = "mg/kg", decimalPlaces = 12,
            laboratory = new[] { new {
                analyticalMethod = DefaultMethod,
                numericInterpretationKind = interpretation.StartsWith("NUMERIC_", StringComparison.Ordinal) ? interpretation : null,
                relativeUncertaintyPercent = interpretation == "NUMERIC_RELATIVE_UNCERTAINTY" ? "10" : null,
                relativeUncertaintyAtZero = false, belowLimit = interpretation == "BELOW_LIMIT",
                ndThresholdKind = interpretation == "ND" ? ndThreshold : null
            } },
            steps = Array.Empty<object>(), asReceivedConfirmed = true,
            effectiveFrom = DateTimeOffset.UtcNow.AddYears(-1), effectiveTo = (DateTimeOffset?)null, supersedesId,
            evidenceRef = Review, applicabilityStatement = Review, reviewedBy = "Synthetic reviewer",
            reviewAuthority = "Isolated integration test", reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        })!.AsObject();

    public static void AddStep(JsonObject body, string process, string input, string output, string lower = "1",
        string upper = "1", string semantics = "STEP_CONCENTRATION", string? anchorStage = null)
    {
        var outputFraction = process == "BAGGING" ? input : output;
        body["steps"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
        {
            id = Guid.NewGuid(), process, inputStage = input, outputStage = output, outputFraction,
            conditions = "UNCONDITIONAL", factorLower = lower, factorUpper = upper,
            factorSemantics = semantics, anchorStage, homogeneousMixing = true
        }));
    }

    private static bool IsMassProcess(string process) =>
        process is "BLENDING" or "BAGGING" or "MERGE" or "CUSTODY_INGRESS" or "CUSTODY_WITHDRAW";

    public async Task<Guid> PublishRuleAsync(JsonObject? body = null, bool adopt = true)
    {
        var request = body ?? RuleBody();
        var packCode = request["code"]!.GetValue<string>();
        var packVersion = request["versionNo"]!.GetValue<int>();
        var commodityId = request["commodityId"]!.GetValue<Guid>();
        var substanceId = request["substanceId"]!.GetValue<Guid>();
        var residueDefinition = request["residueDefinition"]!.GetValue<string>();
        var decimalPlaces = request["decimalPlaces"]!.GetValue<int>();
        var effectiveFrom = request["effectiveFrom"]!.GetValue<DateTimeOffset>();
        var effectiveTo = request["effectiveTo"]?.GetValue<DateTimeOffset?>();
        var reviewedAt = request["reviewedAt"]!.GetValue<DateTimeOffset>();
        var supersedesId = request["supersedesId"]?.GetValue<Guid?>();

        var allSteps = request["steps"]!.AsArray().Select(s => s!.AsObject()).ToArray();
        var chemicalSteps = allSteps.Where(s => !IsMassProcess(s["process"]!.GetValue<string>())).ToArray();
        var massSteps = allSteps.Where(s => IsMassProcess(s["process"]!.GetValue<string>())).ToArray();

        // 1. Layer 1 Mass Default (at least one step required by catalog_publish_residue_mass_default)
        var massDefaultSteps = massSteps.Length > 0
            ? massSteps.Where(s => s["factorLower"]!.GetValue<string>() == "1" && s["factorUpper"]!.GetValue<string>() == "1").ToArray()
            : [];
        if (massDefaultSteps.Length == 0)
        {
            massDefaultSteps =
            [
                JsonSerializer.SerializeToNode(new
                {
                    id = Guid.NewGuid(), process = "CUSTODY_WITHDRAW", inputStage = "HUSK", outputStage = "HUSK",
                    outputFraction = "HUSK", conditions = "UNCONDITIONAL", factorLower = "1", factorUpper = "1",
                    factorSemantics = "STEP_CONCENTRATION", anchorStage = (string?)null, homogeneousMixing = true
                })!.AsObject()
            ];
        }
        var nonUnitMassOverrides = massSteps
            .Where(s => s["factorLower"]!.GetValue<string>() != "1" || s["factorUpper"]!.GetValue<string>() != "1")
            .ToArray();

        var prevMass = MassDefaultsByCommodity.TryGetValue(commodityId, out var pm) ? pm : ((Guid Id, int VersionNo)?)null;
        var massVersion = (prevMass?.VersionNo ?? 0) + 1;
        var massId = Guid.NewGuid();
        await SendAsync(Ledger.Admin, HttpMethod.Post, "/api/residue-mass-defaults", new
        {
            id = massId,
            commodityId,
            versionNo = massVersion,
            supersedesId = prevMass?.Id,
            steps = massDefaultSteps,
            effectiveFrom,
            effectiveTo,
            evidenceRef = Review,
            note = "Scenario mass defaults"
        });
        MassDefaultsByCommodity[commodityId] = (massId, massVersion);
        MassDefaultId = massId;
        MassDefaultVersionNo = massVersion;

        // 2. Layer 2 Method Policies
        var methodPolicyIds = new List<Guid>();
        foreach (var labNode in request["laboratory"]!.AsArray())
        {
            var lab = labNode!.AsObject();
            var methodCode = lab["analyticalMethod"]!.GetValue<string>();
            var methodId = await EnsureMethodAsync(methodCode);
            var prev = MethodPoliciesByCode.TryGetValue(methodCode, out var priorMp) ? priorMp : ((Guid Id, int VersionNo)?)null;
            var mpId = Guid.NewGuid();
            var mpVersion = (prev?.VersionNo ?? 0) + 1;
            await SendAsync(Ledger.Admin, HttpMethod.Post, "/api/residue-method-policies", new
            {
                id = mpId,
                methodId,
                methodCode,
                versionNo = mpVersion,
                supersedesId = prev?.Id,
                numericInterpretationKind = lab["numericInterpretationKind"]?.GetValue<string?>(),
                relativeUncertaintyPercent = lab["relativeUncertaintyPercent"]?.GetValue<string?>(),
                relativeUncertaintyAtZero = lab["relativeUncertaintyAtZero"]!.GetValue<bool>(),
                belowLimit = lab["belowLimit"]!.GetValue<bool>(),
                ndThresholdKind = lab["ndThresholdKind"]?.GetValue<string?>(),
                effectiveFrom,
                effectiveTo,
                evidenceRef = Review,
                note = "Scenario method policy"
            });
            MethodPoliciesByCode[methodCode] = (mpId, mpVersion);
            methodPolicyIds.Add(mpId);
        }

        // 3. Layer 3 System Substance Factor (at least one step or mass override required)
        object[] factorChemSteps = chemicalSteps;
        object[] factorMassOverrides = nonUnitMassOverrides;
        if (factorChemSteps.Length == 0 && factorMassOverrides.Length == 0)
        {
            factorMassOverrides =
            [
                new
                {
                    id = Guid.NewGuid(), process = "CUSTODY_WITHDRAW", inputStage = "HUSK", outputStage = "HUSK",
                    outputFraction = "HUSK", conditions = "UNCONDITIONAL", factorLower = "1", factorUpper = "1",
                    factorSemantics = "STEP_CONCENTRATION", anchorStage = (string?)null, homogeneousMixing = true
                }
            ];
        }
        var factorScope = (commodityId, substanceId);
        var prevFactor = FactorsByScope.TryGetValue(factorScope, out var pf) ? pf : ((Guid Id, int VersionNo)?)null;
        var factorVersion = (prevFactor?.VersionNo ?? 0) + 1;
        var factorId = Guid.NewGuid();
        await SendAsync(Ledger.Admin, HttpMethod.Post, "/api/residue-substance-factors", new
        {
            id = factorId,
            companyId = (Guid?)null,
            commodityId,
            substanceId,
            versionNo = factorVersion,
            supersedesId = prevFactor?.Id,
            residueDefinition,
            unit = "mg/kg",
            decimalPlaces,
            steps = factorChemSteps,
            massOverrides = factorMassOverrides,
            asReceivedConfirmed = true,
            effectiveFrom,
            effectiveTo,
            evidenceRef = Review,
            note = "Scenario system factor"
        });
        FactorsByScope[factorScope] = (factorId, factorVersion);
        FactorId = factorId;
        FactorVersionNo = factorVersion;

        // 4. Layer 4a Commodity Policy Pack
        var packId = request["id"]!.GetValue<Guid>();
        var packPayload = new
        {
            id = packId,
            code = packCode,
            commodityId,
            versionNo = packVersion,
            supersedesId,
            massDefaultVersionId = massId,
            methodPolicyVersionIds = methodPolicyIds.ToArray(),
            factorVersionIds = new[] { factorId },
            asReceivedConfirmed = true,
            effectiveFrom,
            effectiveTo,
            evidenceRef = request["evidenceRef"]!.GetValue<string>(),
            applicabilityStatement = request["applicabilityStatement"]!.GetValue<string>(),
            reviewedBy = request["reviewedBy"]!.GetValue<string>(),
            reviewAuthority = request["reviewAuthority"]!.GetValue<string>(),
            reviewedAt
        };
        await SendAsync(Ledger.Admin, HttpMethod.Post, "/api/residue-packs", packPayload);
        PackId = packId;
        PackVersionNo = packVersion;
        ProfileCode = packCode;

        // 5. Layer 4b Company Pack Adoption (if requested)
        if (adopt)
        {
            await AdoptPackAsync(packCode, packId, effectiveFrom, effectiveTo);
        }
        return packId;
    }

    public async Task<Guid> AdoptPackAsync(string packCode, Guid packVersionId,
        DateTimeOffset? effectiveFrom = null, DateTimeOffset? effectiveTo = null,
        Guid[]? overrideFactorIds = null, HttpClient? client = null, Guid? companyId = null)
    {
        var existing = await GetAsync(client ?? Ledger.Customer, "/api/residue-pack-adoptions");
        var prior = existing.GetProperty("items").EnumerateArray()
            .Where(x => x.GetProperty("packCode").GetString() == packCode)
            .OrderByDescending(x => x.GetProperty("versionNo").GetInt32())
            .ToArray();
        var adoptionId = Guid.NewGuid();
        var versionNo = prior.Length > 0 ? prior[0].GetProperty("versionNo").GetInt32() + 1 : 1;
        Guid? supersedesId = prior.Length > 0 ? prior[0].GetProperty("id").GetGuid() : null;
        await SendAsync(client ?? Ledger.Customer, HttpMethod.Post, "/api/residue-pack-adoptions", new
        {
            id = adoptionId,
            companyId = companyId ?? Ledger.OwnerId,
            packCode,
            packVersionId,
            versionNo,
            supersedesId,
            overrideFactorVersionIds = overrideFactorIds ?? [],
            effectiveFrom = effectiveFrom ?? DateTimeOffset.UtcNow.AddYears(-1),
            effectiveTo,
            evidenceRef = Review,
            applicabilityStatement = Review,
            reviewedBy = "Synthetic reviewer",
            reviewAuthority = "Isolated integration test",
            reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        AdoptionId = adoptionId;
        AdoptionVersionNo = versionNo;
        return adoptionId;
    }

    public JsonObject SelectionBody(SampleIdentity sample, JsonElement report, string? uncertainty = "0.05",
        string? threshold = null, Guid[]? supersededResults = null, Guid? supersedesId = null,
        Guid? substanceId = null)
    {
        var targetSubstance = substanceId ?? SubstanceId;
        return JsonSerializer.SerializeToNode(new
        {
            id = Guid.NewGuid(),
            companyId = Ledger.OwnerId,
            sourceId = sample.SourceLotId,
            substanceId = targetSubstance,
            selectedResultId = report.GetProperty("resultSets")[0].GetProperty("results").EnumerateArray()
                .Single(x => x.GetProperty("substanceId").GetGuid() == targetSubstance).GetProperty("id").GetGuid(),
            supersededResultIds = supersededResults ?? [],
            schemaVersion = 3,
            asReceivedConfirmed = true,
            packCode = ProfileCode,
            profileCode = ProfileCode is null ? null : $"PACK:{ProfileCode}:{targetSubstance}",
            residueDefinition = "SYNTHETIC_ANALYTE",
            absoluteUncertainty = uncertainty,
            reportingThreshold = threshold,
            effectiveFrom = DateTimeOffset.UtcNow.AddYears(-1),
            effectiveTo = (DateTimeOffset?)null,
            supersedesId,
            evidenceRef = Review,
            applicabilityStatement = Review,
            reviewedBy = "Synthetic reviewer",
            reviewAuthority = "Isolated integration test",
            reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        })!.AsObject();
    }

    public async Task<Guid> SelectAsync(SampleIdentity sample, JsonElement report, string? uncertainty = "0.05",
        string? threshold = null, Guid[]? supersededResults = null, Guid? supersedesId = null)
    {
        var body = SelectionBody(sample, report, uncertainty, threshold, supersededResults, supersedesId);
        using var response = await Ledger.Customer.PostAsJsonAsync("/api/residue-report-selections", body);
        var diagnostic = response.StatusCode == System.Net.HttpStatusCode.Created ? "" : await ApplicabilityDiagnosticsAsync(sample.SourceLotId);
        Assert.True(response.StatusCode == System.Net.HttpStatusCode.Created,
            await response.Content.ReadAsStringAsync() + " Fixture applicability: " + diagnostic);
        return body["id"]!.GetValue<Guid>();
    }

    private async Task<string> ApplicabilityDiagnosticsAsync(Guid source)
    {
        await using var connection = new NpgsqlConnection(Ledger.Factory.OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT jsonb_build_object('dbNow',clock_timestamp(),'expectedCommodity',$4::uuid,
              'packs',(SELECT jsonb_agg(jsonb_build_object('id',id,'code',code,'commodity',commodity_id,
                'publishedAt',published_at,'effectiveFrom',effective_from,'effectiveTo',effective_to))
                FROM grainledger.catalog_residue_pack_versions),
              'adoptions',(SELECT jsonb_agg(jsonb_build_object('code',pack_code,'publishedAt',published_at,
                'effectiveFrom',effective_from,'effectiveTo',effective_to))
                FROM grainledger.catalog_residue_pack_adoptions WHERE company_id=$1),
              'source',(SELECT jsonb_build_object('receivedAt',p.received_at,'commodity',coalesce(m.catalog_commodity_id,l.commodity_id))
                FROM grainledger.capture_source_lots sl JOIN grainledger.capture_procurement_items i ON i.id=sl.procurement_item_id
                JOIN grainledger.capture_procurements p ON p.id=i.procurement_id JOIN grainledger.ledger_lots l ON l.id=sl.lot_id
                LEFT JOIN grainledger.ledger_catalog_commodities m ON m.ledger_commodity_id=l.commodity_id WHERE sl.id=$3))::text
            """, connection);
        command.Parameters.AddWithValue(Ledger.OwnerId); command.Parameters.AddWithValue(SubstanceId);
        command.Parameters.AddWithValue(source); command.Parameters.AddWithValue(Ledger.CatalogCommodityId);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    public JsonObject GroupBody(Guid[] sourceIds, Guid[] supportingResultIds, string lower = "0.3", string upper = "0.8",
        string precedence = "UNTESTED_ONLY") => JsonSerializer.SerializeToNode(new
        {
            id = Guid.NewGuid(),
            companyId = Ledger.OwnerId,
            code = $"SYNTHETIC-GROUP-{Guid.NewGuid():N}",
            versionNo = 1,
            substanceId = SubstanceId,
            sourceIds,
            productStage = "RAW_PADDY",
            productIdentity = "RAW_PADDY",
            schemaVersion = 3,
            asReceivedConfirmed = true,
            packCode = ProfileCode,
            profileCode = ProfileCode is null ? null : $"PACK:{ProfileCode}:{SubstanceId}",
            residueDefinition = "SYNTHETIC_ANALYTE",
            lower,
            upper,
            unit = "mg/kg",
            precedence,
            decimalPlaces = 12,
            supportingResultIds,
            effectiveFrom = DateTimeOffset.UtcNow.AddYears(-1),
            effectiveTo = (DateTimeOffset?)null,
            supersedesId = (Guid?)null,
            evidenceRef = Review,
            applicabilityStatement = Review,
            reviewedBy = "Synthetic reviewer",
            reviewAuthority = "Isolated integration test",
            reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        })!.AsObject();

    public async Task<Guid> MixedLocationAsync(string stage = "BLENDED_RICE", string? product = null)
    {
        var locationId = Guid.NewGuid();
        await SendAsync(Ledger.Admin, HttpMethod.Post, "/api/ledger/locations", new
        {
            id = locationId, facilityId = Ledger.FacilityId, name = "SYNTHETIC residue pool", kind = "STORE", mixedBulk = true
        });
        await SendAsync(Ledger.Admin, HttpMethod.Post, "/api/ledger/mixed-bulk-policies", new
        {
            id = Guid.NewGuid(), locationId, ownerId = Ledger.OwnerId, commodityId = Ledger.CommodityId,
            stage, productIdentity = product ?? stage, effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1),
            evidenceId = Ledger.EvidenceId, identityScopeConfirmed = true
        });
        return locationId;
    }

    public Task<JsonElement> BlendCompatibilityAsync(params string[] stages) =>
        SendAsync(Ledger.Admin, HttpMethod.Post, "/api/ledger/compatibilities", new
        {
            id = Guid.NewGuid(), facilityId = Ledger.FacilityId,
            inputProducts = stages.Distinct().Select(stage => $"{Ledger.CommodityId}:{stage}").ToArray(),
            outputCommodityId = Ledger.CommodityId, effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1),
            evidenceId = Ledger.EvidenceId
        });

    public async Task<(Guid LotId, long Revision)> PoolAsync(Guid locationId)
    {
        await using var connection = new NpgsqlConnection(Ledger.Factory.OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT lot_id, revision FROM grainledger.ledger_mixed_bulk_pools WHERE location_id=$1", connection);
        command.Parameters.AddWithValue(locationId);
        await using var row = await command.ExecuteReaderAsync();
        Assert.True(await row.ReadAsync());
        return (row.GetGuid(0), row.GetInt64(1));
    }

    public async Task<Guid> WithdrawAsync(Guid locationId, Guid lotId, long revision, string quantity)
    {
        var transfer = await SendAsync(Ledger.Operator, HttpMethod.Post, "/api/ledger/transfers", new
        {
            id = Guid.NewGuid(), lotId, fromLocationId = locationId, toLocationId = Ledger.SecondLocationId,
            quantityKg = quantity, poolRevision = revision, occurredAt = DateTimeOffset.UtcNow
        });
        return transfer.GetProperty("actualLotId").GetGuid();
    }

    public async Task<string> BusinessStateAsync()
    {
        // Physical projections, source facts, lab originals, HOLD and legal data must not change when evaluating.
        await using var connection = new NpgsqlConnection(Ledger.Factory.OwnerConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT jsonb_build_object(
                'positions', (SELECT jsonb_agg(to_jsonb(t) ORDER BY lot_id, location_id) FROM grainledger.ledger_positions t),
                'postings', (SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM grainledger.ledger_postings t),
                'holds', (SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM grainledger.ledger_holds t),
                'sources', (SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM grainledger.capture_source_lots t),
                'procurements', (SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM grainledger.capture_procurements t),
                'reports', (SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM grainledger.capture_lab_reports t),
                'results', (SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM grainledger.capture_lab_results t),
                'mrl', (SELECT jsonb_agg(to_jsonb(t) ORDER BY id) FROM grainledger.catalog_mrl_versions t))::text
            """, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }
}
