using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using GrainLedger.Api.Features.Identity;
using Npgsql;
using Xunit;
using static GrainLedger.Api.IntegrationTests.LabReportTests;
using static GrainLedger.Api.IntegrationTests.LedgerScenario;
using static GrainLedger.Api.IntegrationTests.ResidueScenario;

namespace GrainLedger.Api.IntegrationTests;

public sealed class ResiduePolicyPackTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Pack_layers_composition_override_and_clear_work_end_to_end()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var methodId = await f.EnsureMethodAsync("LC-MS/MS");
        var hplcId = await f.EnsureMethodAsync("HPLC-UV");
        var now = DateTimeOffset.UtcNow;
        var from = now.AddYears(-1);

        // Layer 1: Mass defaults
        var prevMass = f.MassDefaultsByCommodity.TryGetValue(s.CatalogCommodityId, out var pm) ? pm : ((Guid Id, int VersionNo)?)null;
        var massVersion = (prevMass?.VersionNo ?? 0) + 1;
        var massDefaultId = Guid.NewGuid();
        await SendAsync(s.Admin, HttpMethod.Post, "/api/residue-mass-defaults", new
        {
            id = massDefaultId,
            commodityId = s.CatalogCommodityId,
            versionNo = massVersion,
            supersedesId = prevMass?.Id,
            steps = new[]
            {
                StepObj("BLENDING", "HEAD_RICE", "BLENDED_RICE", "BLENDED_RICE"),
                StepObj("BAGGING", "HEAD_RICE", "BAGGED_RICE", "HEAD_RICE"),
                StepObj("CUSTODY_WITHDRAW", "HEAD_RICE", "HEAD_RICE", "HEAD_RICE")
            },
            effectiveFrom = from,
            effectiveTo = (DateTimeOffset?)null,
            evidenceRef = Review,
            note = "Paddy mass defaults"
        });
        f.MassDefaultsByCommodity[s.CatalogCommodityId] = (massDefaultId, massVersion);
        var massList = await GetAsync(s.Customer, "/api/residue-mass-defaults");
        Assert.Contains(massList.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetGuid() == massDefaultId);
        Assert.Equal(massDefaultId, (await GetAsync(s.Customer, $"/api/residue-mass-defaults/{massDefaultId}")).GetProperty("id").GetGuid());

        // Layer 2: Method policies
        var lcPolicyId = Guid.NewGuid();
        var hplcPolicyId = Guid.NewGuid();
        foreach (var (mpId, mId, mCode) in new[] { (lcPolicyId, methodId, "LC-MS/MS"), (hplcPolicyId, hplcId, "HPLC-UV") })
        {
            var prevMp = f.MethodPoliciesByCode.TryGetValue(mCode, out var pmp) ? pmp : ((Guid Id, int VersionNo)?)null;
            var mpVersion = (prevMp?.VersionNo ?? 0) + 1;
            await SendAsync(s.Admin, HttpMethod.Post, "/api/residue-method-policies", new
            {
                id = mpId,
                methodId = mId,
                methodCode = mCode,
                versionNo = mpVersion,
                supersedesId = prevMp?.Id,
                numericInterpretationKind = "NUMERIC_ABSOLUTE_UNCERTAINTY",
                relativeUncertaintyPercent = (string?)null,
                relativeUncertaintyAtZero = false,
                belowLimit = true,
                ndThresholdKind = "LOD",
                effectiveFrom = from,
                effectiveTo = (DateTimeOffset?)null,
                evidenceRef = Review,
                note = "Synthetic method policy"
            });
            f.MethodPoliciesByCode[mCode] = (mpId, mpVersion);
        }

        // Layer 3: Multi-substance system factors
        var factorAId = Guid.NewGuid();
        var factorBId = Guid.NewGuid();
        foreach (var (fId, subId) in new[] { (factorAId, f.SubstanceId), (factorBId, f.OtherSubstanceId) })
        {
            await SendAsync(s.Admin, HttpMethod.Post, "/api/residue-substance-factors", new
            {
                id = fId,
                companyId = (Guid?)null,
                commodityId = s.CatalogCommodityId,
                substanceId = subId,
                versionNo = 1,
                supersedesId = (Guid?)null,
                residueDefinition = "SYNTHETIC_ANALYTE",
                unit = "mg/kg",
                decimalPlaces = 12,
                steps = new[]
                {
                    StepObj("DRYING", "RAW_PADDY", "DRIED_PADDY", "DRIED_PADDY", "1", "1"),
                    StepObj("MILLING", "DRIED_PADDY", "HEAD_RICE", "HEAD_RICE", "0.5", "0.5")
                },
                massOverrides = Array.Empty<object>(),
                asReceivedConfirmed = true,
                effectiveFrom = from,
                effectiveTo = (DateTimeOffset?)null,
                evidenceRef = Review,
                note = "System factor"
            });
        }

        // Layer 4a: Commodity Policy Pack
        var packCode = $"PACK-COMP-{Guid.NewGuid():N}";
        var packId = Guid.NewGuid();
        await SendAsync(s.Admin, HttpMethod.Post, "/api/residue-packs", new
        {
            id = packId,
            code = packCode,
            commodityId = s.CatalogCommodityId,
            versionNo = 1,
            supersedesId = (Guid?)null,
            massDefaultVersionId = massDefaultId,
            methodPolicyVersionIds = new[] { lcPolicyId, hplcPolicyId },
            factorVersionIds = new[] { factorAId, factorBId },
            asReceivedConfirmed = true,
            effectiveFrom = from,
            effectiveTo = (DateTimeOffset?)null,
            evidenceRef = Review,
            applicabilityStatement = Review,
            reviewedBy = "Synthetic reviewer",
            reviewAuthority = "Isolated integration test",
            reviewedAt = now.AddMinutes(-1)
        });
        f.ProfileCode = packCode;
        Assert.Equal(packId, (await GetAsync(s.Customer, $"/api/residue-packs/{packId}")).GetProperty("id").GetGuid());
        Assert.Contains((await GetAsync(s.Customer, "/api/residue-packs")).GetProperty("items").EnumerateArray(),
            x => x.GetProperty("id").GetGuid() == packId);

        // Layer 4b: Company Pack Adoption
        var adoptionId = await f.AdoptPackAsync(packCode, packId, from);
        Assert.Equal(adoptionId, (await GetAsync(s.Customer, $"/api/residue-pack-adoptions/{adoptionId}")).GetProperty("id").GetGuid());
        Assert.Contains((await GetAsync(s.Customer, "/api/residue-pack-adoptions")).GetProperty("items").EnumerateArray(),
            x => x.GetProperty("id").GetGuid() == adoptionId);

        // F12 propagation rows recorded for both PACK_PUBLISHED and PACK_ADOPTED
        await AssertJournalAsync(packId, "PACK_PUBLISHED", null);
        await AssertJournalAsync(adoptionId, "PACK_ADOPTED", s.OwnerId);

        // Capture evidence + chain processing: DRYING -> MILLING -> BAGGING
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [
            f.Result("0.20", "±0.05", substanceId: f.SubstanceId, method: "LC-MS/MS"),
            f.Result("0.40", "±0.10", substanceId: f.OtherSubstanceId, method: "HPLC-UV")
        ]);
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-report-selections",
            f.SelectionBody(sample, report, "0.05", substanceId: f.SubstanceId));
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-report-selections",
            f.SelectionBody(sample, report, "0.10", substanceId: f.OtherSubstanceId));

        var dried = Output(await s.CommitAsync(await s.DraftAsync("DRYING", [(sample.LotId, "10")], [("DRIED_PADDY", "10")])));
        var head = Output(await s.CommitAsync(await s.DraftAsync("MILLING", [(dried, "10")], [("HEAD_RICE", "10")])));
        var bagged = Output(await s.CommitAsync(await s.DraftAsync("BAGGING", [(head, "10")], [("BAGGED_RICE", "10")], productIdentity: "HEAD_RICE")));

        var sysEval = await f.EvaluateAsync(bagged, substances: [f.SubstanceId, f.OtherSubstanceId]);
        Complete(ResultOf(sysEval, f.SubstanceId), 0.075m, 0.125m);
        Complete(ResultOf(sysEval, f.OtherSubstanceId), 0.15m, 0.25m);

        // Single-cell company override for SubstanceId only -> OtherSubstanceId stays SYSTEM_DEFAULT
        var overrideId = Guid.NewGuid();
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-substance-factors", new
        {
            id = overrideId,
            companyId = (Guid?)s.OwnerId,
            commodityId = s.CatalogCommodityId,
            substanceId = f.SubstanceId,
            versionNo = 1,
            supersedesId = (Guid?)null,
            residueDefinition = "SYNTHETIC_ANALYTE",
            unit = "mg/kg",
            decimalPlaces = 12,
            steps = new[]
            {
                StepObj("DRYING", "RAW_PADDY", "DRIED_PADDY", "DRIED_PADDY", "1", "1"),
                StepObj("MILLING", "DRIED_PADDY", "HEAD_RICE", "HEAD_RICE", "0.8", "0.8")
            },
            massOverrides = Array.Empty<object>(),
            asReceivedConfirmed = true,
            effectiveFrom = from,
            effectiveTo = (DateTimeOffset?)null,
            evidenceRef = Review,
            applicabilityStatement = Review,
            reviewedBy = "Synthetic reviewer",
            reviewAuthority = "Isolated integration test",
            reviewedAt = now.AddMinutes(-1),
            note = "Single-cell milling override"
        });
        await f.AdoptPackAsync(packCode, packId, from, overrideFactorIds: [overrideId]);
        var overriddenEval = await f.EvaluateAsync(bagged, substances: [f.SubstanceId, f.OtherSubstanceId]);
        var overriddenSub = ResultOf(overriddenEval, f.SubstanceId);
        var inheritedOther = ResultOf(overriddenEval, f.OtherSubstanceId);
        Complete(overriddenSub, 0.12m, 0.20m);
        Complete(inheritedOther, 0.15m, 0.25m);
        Assert.Contains(overriddenSub.GetProperty("rules").EnumerateArray(),
            x => x.GetProperty("id").GetGuid() == overrideId && x.GetProperty("policyOrigin").GetString() == "COMPANY_OVERRIDE");
        Assert.All(inheritedOther.GetProperty("rules").EnumerateArray()
            .Where(x => x.GetProperty("kind").GetString() != "REPORT_SELECTION"),
            x => Assert.Equal("SYSTEM_DEFAULT", x.GetProperty("policyOrigin").GetString()));

        // Clear company override -> SubstanceId reverts cleanly to SYSTEM_DEFAULT
        await f.AdoptPackAsync(packCode, packId, from, overrideFactorIds: []);
        var clearedEval = await f.EvaluateAsync(bagged, substances: [f.SubstanceId, f.OtherSubstanceId]);
        Complete(ResultOf(clearedEval, f.SubstanceId), 0.075m, 0.125m);
        Complete(ResultOf(clearedEval, f.OtherSubstanceId), 0.15m, 0.25m);
    }

    [Fact]
    public async Task Pack_version_pinning_and_explicit_v2_upgrade_reevaluates_existing_selections()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [f.Result("0.15", "±0.05")]);

        var v1Body = f.RuleBody();
        AddStep(v1Body, "DRYING", "RAW_PADDY", "DRIED_PADDY", "1", "1");
        AddStep(v1Body, "MILLING", "DRIED_PADDY", "HEAD_RICE", "0.5", "0.5");
        var packV1 = await f.PublishRuleAsync(v1Body);
        await f.SelectAsync(sample, report, "0.05");

        var dried = Output(await s.CommitAsync(await s.DraftAsync("DRYING", [(sample.LotId, "10")], [("DRIED_PADDY", "10")])));
        var head = Output(await s.CommitAsync(await s.DraftAsync("MILLING", [(dried, "10")], [("HEAD_RICE", "10")])));
        Complete(ResultOf(await f.EvaluateAsync(head), f.SubstanceId), 0.05m, 0.10m);

        // Publish Pack v2 without adopting it yet
        var v2Body = (JsonObject)v1Body.DeepClone();
        v2Body["id"] = Guid.NewGuid();
        v2Body["versionNo"] = 2;
        v2Body["supersedesId"] = packV1;
        v2Body["steps"]![1]!["factorLower"] = "0.8";
        v2Body["steps"]![1]!["factorUpper"] = "0.8";
        var packV2 = await f.PublishRuleAsync(v2Body, adopt: false);

        // Company adoption stays pinned on Pack v1 until explicitly upgraded
        Complete(ResultOf(await f.EvaluateAsync(head), f.SubstanceId), 0.05m, 0.10m);

        // Explicit 1-click upgrade to Pack v2 immediately recalculates using existing selection
        await f.AdoptPackAsync(f.ProfileCode!, packV2);
        Complete(ResultOf(await f.EvaluateAsync(head), f.SubstanceId), 0.08m, 0.16m);
    }

    [Fact]
    public async Task Cumulative_concentration_and_missing_step_fail_closed()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [f.Result("0.15", "±0.05")]);

        var body = f.RuleBody();
        AddStep(body, "DRYING", "RAW_PADDY", "DRIED_PADDY", "1.5", "1.5");
        AddStep(body, "MILLING", "DRIED_PADDY", "HEAD_RICE", "0.4", "0.4",
            semantics: "CUMULATIVE_CONCENTRATION", anchorStage: "RAW_PADDY");
        await f.PublishRuleAsync(body);
        await f.SelectAsync(sample, report, "0.05");

        var dried = Output(await s.CommitAsync(await s.DraftAsync("DRYING", [(sample.LotId, "10")], [("DRIED_PADDY", "10")])));
        var head = Output(await s.CommitAsync(await s.DraftAsync("MILLING", [(dried, "10")], [("HEAD_RICE", "10")])));
        // Cumulative factor 0.4 anchored at RAW_PADDY [0.10, 0.20] => [0.04, 0.08] (does not double-multiply DRYING)
        Complete(ResultOf(await f.EvaluateAsync(head), f.SubstanceId), 0.04m, 0.08m);

        // BAGGING is not in MassDefaults / Factor -> fails closed
        var bagged = Output(await s.CommitAsync(await s.DraftAsync("BAGGING", [(head, "10")], [("BAGGED_RICE", "10")], productIdentity: "HEAD_RICE")));
        Unresolved(ResultOf(await f.EvaluateAsync(bagged), f.SubstanceId));
    }

    [Fact]
    public async Task Controlled_analytical_method_catalog_validates_canonicalizes_and_retires_safely()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));

        // Unknown method rejected on POST /api/lab-reports
        var unknownRequest = ReportRequest([ResultSet(sample, [f.Result(method: "MAGIC-9000")])]);
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/lab-reports", unknownRequest, HttpStatusCode.BadRequest);

        // Case/whitespace variant canonicalizes cleanly
        var canonicalRequest = ReportRequest([ResultSet(sample, [f.Result(method: "  lc-ms/ms  ")])]);
        var canonicalId = EntityId(canonicalRequest);
        await SendAsync(s.Customer, HttpMethod.Post, "/api/lab-reports", canonicalRequest);
        var canonicalReport = await GetAsync(s.Customer, $"/api/lab-reports/{canonicalId}");
        Assert.Equal("LC-MS/MS", canonicalReport.GetProperty("resultSets")[0].GetProperty("results")[0].GetProperty("method").GetString());

        // Create custom method, confirm report using case variant, select and evaluate
        var customCode = $"CUSTOM-{Guid.NewGuid():N}"[..16];
        var customMethodId = await f.EnsureMethodAsync(customCode, "Custom chromatography");
        var rule = f.RuleBody();
        rule["laboratory"]![0]!["analyticalMethod"] = customCode;
        await f.PublishRuleAsync(rule);

        var customReq = ReportRequest([ResultSet(sample, [f.Result("0.15", "±0.05", method: customCode.ToLowerInvariant())])]);
        var customReportId = EntityId(customReq);
        await SendAsync(s.Customer, HttpMethod.Post, "/api/lab-reports", customReq);
        var customReport = await GetAsync(s.Customer, $"/api/lab-reports/{customReportId}");
        Assert.Equal(customCode, customReport.GetProperty("resultSets")[0].GetProperty("results")[0].GetProperty("method").GetString());
        await SendAsync(s.Customer, HttpMethod.Post, $"/api/lab-reports/{customReportId}/confirm", ConfirmRequest(customReport, sample));
        await f.SelectAsync(sample, customReport, "0.05");

        var historicalId = Guid.NewGuid();
        var historical = await f.EvaluateAsync(sample.LotId, historicalId);
        Complete(ResultOf(historical, f.SubstanceId), 0.1m, 0.2m);

        // Deactivate custom method
        await SendAsync(s.Admin, HttpMethod.Patch, $"/api/analytical-methods/{customMethodId}/status", new { isActive = false });

        // Subsequent POST and PUT using deactivated method fail with 400
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/lab-reports",
            ReportRequest([ResultSet(sample, [f.Result(method: customCode)])]), HttpStatusCode.BadRequest);
        var pendingReq = ReportRequest([ResultSet(sample, [f.Result(method: "LC-MS/MS")])]);
        var pendingId = EntityId(pendingReq);
        await SendAsync(s.Customer, HttpMethod.Post, "/api/lab-reports", pendingReq);
        var editReq = pendingReq.DeepClone().AsObject();
        editReq["clientOperationId"] = Guid.NewGuid();
        editReq["payload"]!["contentBase64"] = null;
        editReq["payload"]!["resultSets"]![0]!["results"]![0]!["method"] = customCode;
        await RejectedAsync(s.Customer, HttpMethod.Put, $"/api/lab-reports/{pendingId}", editReq, HttpStatusCode.BadRequest);

        // New lot evaluation using deactivated method fails closed; historical evaluation stays intact
        Unresolved(ResultOf(await f.EvaluateAsync(sample.LotId), f.SubstanceId));
        Assert.Equal(historical.GetRawText(), (await GetAsync(s.Customer,
            $"/api/ledger/lots/{sample.LotId}/residue-evaluations/{historicalId}")).GetRawText());
    }

    [Fact]
    public async Task Permissions_tenant_isolation_and_adoption_idempotency()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var (farmerUser, farmerSession) = await factory.SeedUserAsync(Roles.Farmer, s.OwnerId);
        using var farmer = factory.CreateRealCookieClient(farmerUser, farmerSession);
        await CsrfAsync(farmer);

        var endpoints = new[]
        {
            "/api/analytical-methods",
            "/api/residue-method-policies",
            "/api/residue-mass-defaults",
            "/api/residue-substance-factors",
            "/api/residue-packs",
            "/api/residue-pack-adoptions"
        };
        foreach (var endpoint in endpoints)
        {
            using var getResp = await farmer.GetAsync(endpoint);
            Assert.Equal(HttpStatusCode.Forbidden, getResp.StatusCode);
            object postBody = endpoint == "/api/residue-substance-factors"
                ? new
                {
                    id = Guid.NewGuid(),
                    companyId = (Guid?)s.OwnerId,
                    commodityId = s.CatalogCommodityId,
                    substanceId = f.SubstanceId,
                    versionNo = 99,
                    supersedesId = (Guid?)null,
                    residueDefinition = "SYNTHETIC_ANALYTE",
                    unit = "mg/kg",
                    decimalPlaces = 12,
                    steps = new[] { StepObj("DRYING", "RAW_PADDY", "DRIED_PADDY", "DRIED_PADDY") },
                    massOverrides = Array.Empty<object>(),
                    asReceivedConfirmed = true,
                    effectiveFrom = DateTimeOffset.UtcNow.AddYears(-1),
                    evidenceRef = Review,
                    applicabilityStatement = Review,
                    reviewedBy = "Synthetic reviewer",
                    reviewAuthority = "Isolated integration test",
                    reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                }
                : new { id = Guid.NewGuid() };
            await RejectedAsync(farmer, HttpMethod.Post, endpoint, postBody, HttpStatusCode.Forbidden);
        }

        // Customer cannot mutate global policy catalogs
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/analytical-methods",
            new { id = Guid.NewGuid(), code = "FORBIDDEN", displayName = "Forbidden" }, HttpStatusCode.Forbidden);
        var lcId = await f.EnsureMethodAsync("LC-MS/MS");
        await RejectedAsync(s.Customer, HttpMethod.Patch, $"/api/analytical-methods/{lcId}/status", new { isActive = false }, HttpStatusCode.Forbidden);
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/residue-mass-defaults", new { id = Guid.NewGuid() }, HttpStatusCode.Forbidden);
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/residue-method-policies", new { id = Guid.NewGuid() }, HttpStatusCode.Forbidden);
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/residue-packs", new { id = Guid.NewGuid() }, HttpStatusCode.Forbidden);

        // Publish a pack, test adoption idempotent replay and conflict
        var packId = await f.PublishRuleAsync(adopt: false);
        var adoptionId = Guid.NewGuid();
        var adoptionPayload = new JsonObject
        {
            ["id"] = adoptionId,
            ["companyId"] = s.OwnerId,
            ["packCode"] = f.ProfileCode!,
            ["packVersionId"] = packId,
            ["versionNo"] = 1,
            ["supersedesId"] = null,
            ["overrideFactorVersionIds"] = new JsonArray(),
            ["effectiveFrom"] = DateTimeOffset.UtcNow.AddYears(-1),
            ["effectiveTo"] = null,
            ["evidenceRef"] = Review,
            ["applicabilityStatement"] = Review,
            ["reviewedBy"] = "Synthetic reviewer",
            ["reviewAuthority"] = "Isolated integration test",
            ["reviewedAt"] = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-pack-adoptions", adoptionPayload);
        var replay = await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-pack-adoptions", adoptionPayload);
        Assert.Equal(adoptionId, replay.GetProperty("id").GetGuid());
        Assert.Single((await GetAsync(s.Customer, "/api/residue-pack-adoptions")).GetProperty("items").EnumerateArray());

        var conflict = (JsonObject)adoptionPayload.DeepClone();
        conflict["applicabilityStatement"] = "Mutated replay cannot reuse UUID";
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/residue-pack-adoptions", conflict, HttpStatusCode.Conflict);
    }

    private async Task AssertJournalAsync(Guid subjectId, string causeKind, Guid? companyId)
    {
        await using var owner = new NpgsqlConnection(factory.OwnerConnectionString);
        await owner.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT count(*) FROM grainledger.ledger_residue_changes WHERE subject_id=$1 AND cause_kind=$2 AND company_id IS NOT DISTINCT FROM $3",
            owner);
        cmd.Parameters.AddWithValue(subjectId);
        cmd.Parameters.AddWithValue(causeKind);
        cmd.Parameters.AddWithValue(companyId is null ? DBNull.Value : companyId.Value);
        Assert.True((long)(await cmd.ExecuteScalarAsync())! >= 1);
    }

    private static object StepObj(string process, string inputStage, string outputStage, string outputFraction,
        string factorLower = "1", string factorUpper = "1") => new
    {
        id = Guid.NewGuid(),
        process,
        inputStage,
        outputStage,
        outputFraction,
        conditions = "UNCONDITIONAL",
        factorLower,
        factorUpper,
        factorSemantics = "STEP_CONCENTRATION",
        anchorStage = (string?)null,
        homogeneousMixing = true
    };
}
