using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using GrainLedger.Api.Features.Catalogs;
using Npgsql;
using NpgsqlTypes;
using Xunit;
using static GrainLedger.Api.IntegrationTests.LabReportTests;
using static GrainLedger.Api.IntegrationTests.LedgerScenario;
using static GrainLedger.Api.IntegrationTests.ResidueScenario;

namespace GrainLedger.Api.IntegrationTests;

public sealed class ResidueCompanyPolicyTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Reviewed_adoption_override_and_return_preserve_company_scope_history_and_replay()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [f.Result(uncertainty: null)]);
        var rule = Relative(f, "10");
        AddStep(rule, "DRYING", "RAW_PADDY", "DRIED_PADDY", "1", "1");
        var packId = await f.PublishRuleAsync(rule, adopt: false);
        var dried = Output(await s.CommitAsync(await s.DraftAsync("DRYING", [(sample.LotId, "10")], [("DRIED_PADDY", "10")])));
        var noAdoption = await f.EvaluateAsync(dried);
        Unresolved(ResultOf(noAdoption, f.SubstanceId));

        var packCode = rule["code"]!.GetValue<string>();
        var adoptionId = await f.AdoptPackAsync(packCode, packId);
        await f.SelectAsync(sample, report, uncertainty: null);
        var inheritedId = Guid.NewGuid();
        var inherited = await f.EvaluateAsync(dried, inheritedId);
        var inheritedResult = ResultOf(inherited, f.SubstanceId);
        Complete(inheritedResult, 0.135m, 0.165m);
        var reference = inheritedResult.GetProperty("rules").EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == packId);
        Assert.Equal("SYSTEM_DEFAULT", reference.GetProperty("policyOrigin").GetString());
        Assert.Equal(adoptionId, reference.GetProperty("policySettingId").GetGuid());
        Assert.Equal(1, reference.GetProperty("policySettingVersion").GetInt32());
        var uncertainty = Assert.Single(inheritedResult.GetProperty("provenance").EnumerateArray());
        Assert.Equal("10", uncertainty.GetProperty("relativeUncertaintyPercent").GetString());
        Assert.Equal(0.015m, Decimal(uncertainty.GetProperty("absoluteUncertainty")));

        var overrideFactorId = Guid.NewGuid();
        var overrideBody = new JsonObject
        {
            ["id"] = overrideFactorId,
            ["companyId"] = s.OwnerId,
            ["commodityId"] = s.CatalogCommodityId,
            ["substanceId"] = f.SubstanceId,
            ["versionNo"] = 1,
            ["supersedesId"] = null,
            ["residueDefinition"] = "SYNTHETIC_ANALYTE",
            ["unit"] = "mg/kg",
            ["decimalPlaces"] = 12,
            ["steps"] = new JsonArray(),
            ["massOverrides"] = new JsonArray(),
            ["asReceivedConfirmed"] = true,
            ["effectiveFrom"] = DateTimeOffset.UtcNow.AddYears(-1),
            ["effectiveTo"] = null,
            ["evidenceRef"] = Review,
            ["applicabilityStatement"] = Review,
            ["reviewedBy"] = "Synthetic reviewer",
            ["reviewAuthority"] = "Isolated integration test",
            ["reviewedAt"] = DateTimeOffset.UtcNow.AddMinutes(-1),
            ["note"] = "Company drying factor override"
        };
        AddStep(overrideBody, "DRYING", "RAW_PADDY", "DRIED_PADDY", "2", "2");
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-substance-factors", overrideBody);
        var overrideAdoptionId = await f.AdoptPackAsync(packCode, packId, overrideFactorIds: [overrideFactorId]);
        var own = ResultOf(await f.EvaluateAsync(dried), f.SubstanceId);
        Complete(own, 0.27m, 0.33m);
        var ownReference = own.GetProperty("rules").EnumerateArray()
            .First(x => x.GetProperty("id").GetGuid() == overrideFactorId);
        Assert.Equal("COMPANY_OVERRIDE", ownReference.GetProperty("policyOrigin").GetString());
        Assert.Equal(overrideAdoptionId, ownReference.GetProperty("policySettingId").GetGuid());

        using var other = await CreateAsync(factory);
        var foreign = new ResidueScenario(other);
        var otherSample = await SampleAsync(other, await other.ReceiptAsync("10"));
        var (_, otherReport) = await foreign.ReportAsync(otherSample, [f.Result(uncertainty: null)]);
        await foreign.AdoptPackAsync(packCode, packId);
        var otherDried = Output(await other.CommitAsync(await other.DraftAsync("DRYING", [(otherSample.LotId, "10")], [("DRIED_PADDY", "10")])));
        var foreignSelection = foreign.SelectionBody(otherSample, otherReport, uncertainty: null, substanceId: f.SubstanceId);
        foreignSelection["packCode"] = packCode;
        foreignSelection["profileCode"] = $"PACK:{packCode}:{f.SubstanceId}";
        await SendAsync(other.Customer, HttpMethod.Post, "/api/residue-report-selections", foreignSelection);
        Complete(ResultOf(await foreign.EvaluateAsync(otherDried, substances: [f.SubstanceId]), f.SubstanceId), 0.135m, 0.165m);
        var foreignFactors = await GetAsync(other.Customer, "/api/residue-substance-factors");
        Assert.DoesNotContain(foreignFactors.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetGuid() == overrideFactorId);

        await f.AdoptPackAsync(packCode, packId, overrideFactorIds: []);
        Complete(ResultOf(await f.EvaluateAsync(dried), f.SubstanceId), 0.135m, 0.165m);
        Assert.Equal(inherited.GetRawText(), (await f.EvaluateAsync(dried, inheritedId)).GetRawText());
        Assert.Equal(noAdoption.GetRawText(), (await GetAsync(s.Customer,
            $"/api/ledger/lots/{dried}/residue-evaluations/{noAdoption.GetProperty("id").GetGuid()}")).GetRawText());
    }

    [Theory]
    [InlineData("0.15", null, null, false, "0.135", "0.165")]
    [InlineData("0.15", "Laboratory expanded uncertainty requires normalization", null, false, null, null)]
    [InlineData("0.15", "±0.05", "0.05", false, "0.1", "0.2")]
    [InlineData("0", null, null, false, null, null)]
    [InlineData("0", null, null, true, "0", "0")]
    public async Task Relative_policy_respects_report_uncertainty_and_explicit_zero_boundary(
        string value, string? rawUncertainty, string? absolute, bool atZero, string? lower, string? upper)
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [f.Result(value, rawUncertainty)]);
        var rule = Relative(f, "10");
        rule["laboratory"]![0]!["relativeUncertaintyAtZero"] = atZero;
        await f.PublishRuleAsync(rule);
        await f.SelectAsync(sample, report, absolute);
        var result = ResultOf(await f.EvaluateAsync(sample.LotId), f.SubstanceId);
        if (lower is null) Unresolved(result);
        else Complete(result, decimal.Parse(lower, System.Globalization.CultureInfo.InvariantCulture),
            decimal.Parse(upper!, System.Globalization.CultureInfo.InvariantCulture));
        if (absolute is not null)
        {
            var provenance = Assert.Single(result.GetProperty("provenance").EnumerateArray());
            Assert.Equal(0.05m, Decimal(provenance.GetProperty("absoluteUncertainty")));
            Assert.NotEqual("NUMERIC_RELATIVE_UNCERTAINTY", provenance.GetProperty("uncertaintyMode").GetString());
        }
    }

    [Fact]
    public async Task Preview_uses_confirmed_proposed_selection_without_persisting_or_changing_business_state()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [f.Result(uncertainty: null)]);
        await f.PublishRuleAsync(Relative(f, "10"));
        var selection = f.SelectionBody(sample, report, uncertainty: null);
        var before = await f.BusinessStateAsync();
        var selectionHistory = await GetAsync(s.Customer, "/api/residue-report-selections");
        var preview = await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-report-selections/preview", selection);
        Assert.Equal(0.135m, Decimal(preview.GetProperty("lower")));
        Assert.Equal(0.165m, Decimal(preview.GetProperty("upper")));
        Assert.Empty(preview.GetProperty("reasons").EnumerateArray());
        Assert.Equal(selectionHistory.GetRawText(), (await GetAsync(s.Customer, "/api/residue-report-selections")).GetRawText());
        Assert.Empty((await GetAsync(s.Customer, $"/api/ledger/lots/{sample.LotId}/residue-evaluations")).GetProperty("items").EnumerateArray());
        Assert.Equal(before, await f.BusinessStateAsync());
        await RejectedAsync(s.ForeignCustomer, HttpMethod.Post, "/api/residue-report-selections/preview", selection, HttpStatusCode.Forbidden);
        selection["companyId"] = s.ForeignOwnerId;
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/residue-report-selections/preview", selection, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Selection_preview_without_as_received_confirmation_cannot_use_group_first_bound()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [f.Result(uncertainty: null)]);
        await f.PublishRuleAsync(Relative(f, "10"));
        var resultId = report.GetProperty("resultSets")[0].GetProperty("results")[0].GetProperty("id").GetGuid();
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-source-groups",
            f.GroupBody([sample.SourceLotId], [resultId], precedence: "GROUP_FIRST"));
        var selection = f.SelectionBody(sample, report, uncertainty: null);
        var confirmed = await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-report-selections/preview", selection);
        Assert.Equal(0.3m, Decimal(confirmed.GetProperty("lower")));
        Assert.Equal(0.8m, Decimal(confirmed.GetProperty("upper")));

        var before = await f.BusinessStateAsync();
        var selections = await GetAsync(s.Customer, "/api/residue-report-selections");
        var groups = await GetAsync(s.Customer, "/api/residue-source-groups");
        var evaluations = await GetAsync(s.Customer, $"/api/ledger/lots/{sample.LotId}/residue-evaluations");
        selection["asReceivedConfirmed"] = false;
        var preview = await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-report-selections/preview", selection);
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("lower").ValueKind);
        Assert.Equal(JsonValueKind.Null, preview.GetProperty("upper").ValueKind);
        Assert.Contains(preview.GetProperty("reasons").EnumerateArray(),
            x => x.GetString() == "As-received concentration confirmation required for residue bounds");
        Assert.Equal(selections.GetRawText(), (await GetAsync(s.Customer, "/api/residue-report-selections")).GetRawText());
        Assert.Equal(groups.GetRawText(), (await GetAsync(s.Customer, "/api/residue-source-groups")).GetRawText());
        Assert.Equal(evaluations.GetRawText(), (await GetAsync(s.Customer, $"/api/ledger/lots/{sample.LotId}/residue-evaluations")).GetRawText());
        Assert.Equal(before, await f.BusinessStateAsync());
    }

    [Fact]
    public async Task Company_override_merges_step_level_and_clear_restores_system_profile()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [f.Result(uncertainty: null)]);
        var system = Relative(f, "10");
        AddStep(system, "DRYING", "RAW_PADDY", "DRIED_PADDY", "1", "1");
        AddStep(system, "MILLING", "DRIED_PADDY", "HEAD_RICE", "0.5", "0.5");
        var packId = await f.PublishRuleAsync(system, adopt: false);
        var packCode = system["code"]!.GetValue<string>();
        await f.AdoptPackAsync(packCode, packId);
        await f.SelectAsync(sample, report, uncertainty: null);
        var dried = Output(await s.CommitAsync(await s.DraftAsync("DRYING", [(sample.LotId, "10")], [("DRIED_PADDY", "10")])));
        var head = Output(await s.CommitAsync(await s.DraftAsync("MILLING", [(dried, "10")], [("HEAD_RICE", "10")])));
        Complete(ResultOf(await f.EvaluateAsync(head), f.SubstanceId), 0.0675m, 0.0825m);

        // Single-cell company override changes only DRYING while inheriting MILLING=0.5 from system factor
        var overrideId = Guid.NewGuid();
        var companyFactor = new JsonObject
        {
            ["id"] = overrideId,
            ["companyId"] = s.OwnerId,
            ["commodityId"] = s.CatalogCommodityId,
            ["substanceId"] = f.SubstanceId,
            ["versionNo"] = 1,
            ["supersedesId"] = null,
            ["residueDefinition"] = "SYNTHETIC_ANALYTE",
            ["unit"] = "mg/kg",
            ["decimalPlaces"] = 12,
            ["steps"] = new JsonArray(),
            ["massOverrides"] = new JsonArray(),
            ["asReceivedConfirmed"] = true,
            ["effectiveFrom"] = DateTimeOffset.UtcNow.AddYears(-1),
            ["effectiveTo"] = null,
            ["evidenceRef"] = Review,
            ["applicabilityStatement"] = Review,
            ["reviewedBy"] = "Synthetic reviewer",
            ["reviewAuthority"] = "Isolated integration test",
            ["reviewedAt"] = DateTimeOffset.UtcNow.AddMinutes(-1),
            ["note"] = "Single-cell DRYING factor override"
        };
        AddStep(companyFactor, "DRYING", "RAW_PADDY", "DRIED_PADDY", "2", "2");
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-substance-factors", companyFactor);
        await f.AdoptPackAsync(packCode, packId, overrideFactorIds: [overrideId]);
        Complete(ResultOf(await f.EvaluateAsync(head), f.SubstanceId), 0.135m, 0.165m);
        await f.AdoptPackAsync(packCode, packId, overrideFactorIds: []);
        Complete(ResultOf(await f.EvaluateAsync(head), f.SubstanceId), 0.0675m, 0.0825m);
    }

    [Theory]
    [InlineData("adoption-after-source")]
    [InlineData("expired-adoption")]
    public async Task Adoption_outside_source_window_cannot_bind_report(string missing)
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [f.Result(uncertainty: null)]);
        var rule = Relative(f, "10");
        var packId = await f.PublishRuleAsync(rule, adopt: false);
        var effectiveFrom = missing == "adoption-after-source" ? DateTimeOffset.UtcNow.AddSeconds(1) : DateTimeOffset.UtcNow.AddYears(-1);
        var effectiveTo = missing == "expired-adoption" ? DateTimeOffset.UtcNow.AddDays(-1) : (DateTimeOffset?)null;
        await f.AdoptPackAsync(rule["code"]!.GetValue<string>(), packId, effectiveFrom, effectiveTo);
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/residue-report-selections",
            f.SelectionBody(sample, report, uncertainty: null), HttpStatusCode.BadRequest);
        Unresolved(ResultOf(await f.EvaluateAsync(sample.LotId), f.SubstanceId));
    }

    [Fact]
    public async Task Own_company_policy_permission_does_not_grant_global_foreign_or_unreviewed_publication()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var system = Relative(f, "10");
        var packId = await f.PublishRuleAsync(system, adopt: false);
        var ownId = Guid.NewGuid();
        var ownFactor = new JsonObject
        {
            ["id"] = ownId,
            ["companyId"] = s.OwnerId,
            ["commodityId"] = s.CatalogCommodityId,
            ["substanceId"] = f.SubstanceId,
            ["versionNo"] = 1,
            ["supersedesId"] = null,
            ["residueDefinition"] = "SYNTHETIC_ANALYTE",
            ["unit"] = "mg/kg",
            ["decimalPlaces"] = 12,
            ["steps"] = new JsonArray(),
            ["massOverrides"] = new JsonArray(),
            ["asReceivedConfirmed"] = true,
            ["effectiveFrom"] = DateTimeOffset.UtcNow.AddYears(-1),
            ["effectiveTo"] = null,
            ["evidenceRef"] = Review,
            ["applicabilityStatement"] = Review,
            ["reviewedBy"] = "Synthetic reviewer",
            ["reviewAuthority"] = "Isolated integration test",
            ["reviewedAt"] = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        AddStep(ownFactor, "DRYING", "RAW_PADDY", "DRIED_PADDY");
        await RejectedAsync(s.Admin, HttpMethod.Post, "/api/residue-substance-factors", ownFactor, HttpStatusCode.Forbidden);
        await RejectedAsync(s.ForeignCustomer, HttpMethod.Post, "/api/residue-substance-factors", ownFactor, HttpStatusCode.Forbidden);
        var globalFactor = (JsonObject)ownFactor.DeepClone();
        globalFactor["id"] = Guid.NewGuid();
        globalFactor["companyId"] = null;
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/residue-substance-factors", globalFactor, HttpStatusCode.Forbidden);
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-substance-factors", ownFactor);
        Assert.Equal(ownId, (await GetAsync(s.Customer, $"/api/residue-substance-factors/{ownId}")).GetProperty("id").GetGuid());
        foreach (var reader in new[] { s.Admin, s.ForeignCustomer })
        {
            using var hidden = await reader.GetAsync($"/api/residue-substance-factors/{ownId}");
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        }
        var adoptionBody = AdoptionBody(s.OwnerId, system["code"]!.GetValue<string>(), packId);
        foreach (var client in new[] { s.Admin, s.ForeignCustomer, s.Purchaser, s.Operator })
            await RejectedAsync(client, HttpMethod.Post, "/api/residue-pack-adoptions", adoptionBody, HttpStatusCode.Forbidden);
        var adoptionId = adoptionBody["id"]!.GetValue<Guid>();
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-pack-adoptions", adoptionBody);
        using var foreignAdoption = await s.ForeignCustomer.GetAsync($"/api/residue-pack-adoptions/{adoptionId}");
        Assert.Equal(HttpStatusCode.NotFound, foreignAdoption.StatusCode);
        var forgedScope = AdoptionBody(s.ForeignOwnerId, system["code"]!.GetValue<string>(), packId);
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/residue-pack-adoptions", forgedScope, HttpStatusCode.Forbidden);
        var unreviewedPack = new
        {
            id = Guid.NewGuid(),
            code = $"UNREV-{Guid.NewGuid():N}",
            commodityId = s.CatalogCommodityId,
            versionNo = 1,
            massDefaultVersionId = f.MassDefaultId,
            methodPolicyVersionIds = new[] { f.MethodPoliciesByCode[DefaultMethod].Id },
            factorVersionIds = new[] { f.FactorId },
            asReceivedConfirmed = true,
            effectiveFrom = DateTimeOffset.UtcNow.AddYears(-1),
            evidenceRef = Review,
            applicabilityStatement = Review,
            reviewedBy = "",
            reviewAuthority = "Isolated integration test",
            reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        await RejectedAsync(s.Admin, HttpMethod.Post, "/api/residue-packs", unreviewedPack, HttpStatusCode.BadRequest);
        var methodId = await f.EnsureMethodAsync();
        foreach (var invalid in new[] { "-1", "1e1", "10%" })
        {
            await RejectedAsync(s.Admin, HttpMethod.Post, "/api/residue-method-policies", new
            {
                id = Guid.NewGuid(),
                methodId,
                methodCode = DefaultMethod,
                versionNo = 99,
                supersedesId = f.MethodPoliciesByCode[DefaultMethod].Id,
                numericInterpretationKind = "NUMERIC_RELATIVE_UNCERTAINTY",
                relativeUncertaintyPercent = invalid,
                relativeUncertaintyAtZero = false,
                belowLimit = false,
                effectiveFrom = DateTimeOffset.UtcNow.AddYears(-1),
                evidenceRef = Review
            }, HttpStatusCode.BadRequest);
        }
    }

    [Fact]
    public async Task Relative_uncertainty_does_not_supply_missing_process_rules_or_nd_thresholds()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [f.Result(uncertainty: null)]);
        var profile = Relative(f, "10");
        profile["laboratory"]![0]!["ndThresholdKind"] = "REPORTING_THRESHOLD";
        await f.PublishRuleAsync(profile);
        await f.SelectAsync(sample, report, uncertainty: null);
        var dried = Output(await s.CommitAsync(await s.DraftAsync("DRYING", [(sample.LotId, "10")], [("DRIED_PADDY", "10")])));
        Unresolved(ResultOf(await f.EvaluateAsync(dried), f.SubstanceId));
        var revision = (JsonObject)profile.DeepClone();
        revision["id"] = Guid.NewGuid();
        revision["versionNo"] = 2;
        revision["supersedesId"] = profile["id"]!.DeepClone();
        AddStep(revision, "DRYING", "RAW_PADDY", "DRIED_PADDY");
        await f.PublishRuleAsync(revision);
        var result = ResultOf(await f.EvaluateAsync(dried), f.SubstanceId);
        Complete(result, 0.135m, 0.165m);
        var stepId = revision["steps"]![0]!["id"]!.GetValue<Guid>();
        var reference = result.GetProperty("rules").EnumerateArray().Single(x =>
            x.GetProperty("id").GetGuid() == f.FactorId!.Value &&
            x.GetProperty("componentKey").GetString() == $"factor:{stepId}");
        Assert.Equal("SYSTEM_DEFAULT", reference.GetProperty("policyOrigin").GetString());
        Assert.Equal(2, reference.GetProperty("policySettingVersion").GetInt32());

        var ndSample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, nd) = await f.ReportAsync(ndSample, [f.Result(null, null, "NOT_DETECTED", lod: null, loq: null)]);
        await f.SelectAsync(ndSample, nd, uncertainty: null);
        Unresolved(ResultOf(await f.EvaluateAsync(ndSample.LotId), f.SubstanceId));
    }

    [Fact]
    public async Task Tiny_relative_uncertainty_stays_exact_until_final_processing_rounding()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [f.Result(uncertainty: null)]);
        var profile = Relative(f, "0.000000000000000001");
        AddStep(profile, "DRYING", "RAW_PADDY", "DRIED_PADDY", "1000000000000", "1000000000000");
        await f.PublishRuleAsync(profile);
        await f.SelectAsync(sample, report, uncertainty: null);
        var dried = Output(await s.CommitAsync(await s.DraftAsync("DRYING", [(sample.LotId, "10")], [("DRIED_PADDY", "10")])));
        Complete(ResultOf(await f.EvaluateAsync(dried), f.SubstanceId), 149999999999.9999999985m, 150000000000.0000000015m);
    }

    [Fact]
    public async Task Returned_inheritance_ignores_unused_override_applicability_for_another_adopted_profile()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        await f.EnsureMethodAsync("OTHER_REVIEWED_METHOD");
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var resultBody = JsonSerializer.SerializeToNode(f.Result(uncertainty: null))!.AsObject();
        resultBody["method"] = "OTHER_REVIEWED_METHOD";
        var (_, report) = await f.ReportAsync(sample, [resultBody]);
        var systemA = Relative(f, "10");
        var packAId = await f.PublishRuleAsync(systemA, adopt: false);
        var packACode = systemA["code"]!.GetValue<string>();
        await f.AdoptPackAsync(packACode, packAId);
        var overrideFactorAId = Guid.NewGuid();
        var overrideFactorA = new JsonObject
        {
            ["id"] = overrideFactorAId,
            ["companyId"] = s.OwnerId,
            ["commodityId"] = s.CatalogCommodityId,
            ["substanceId"] = f.SubstanceId,
            ["versionNo"] = 1,
            ["supersedesId"] = null,
            ["residueDefinition"] = "SYNTHETIC_ANALYTE",
            ["unit"] = "mg/kg",
            ["decimalPlaces"] = 12,
            ["steps"] = new JsonArray(),
            ["massOverrides"] = new JsonArray(),
            ["asReceivedConfirmed"] = true,
            ["effectiveFrom"] = DateTimeOffset.UtcNow.AddYears(-1),
            ["effectiveTo"] = null,
            ["evidenceRef"] = Review,
            ["applicabilityStatement"] = Review,
            ["reviewedBy"] = "Synthetic reviewer",
            ["reviewAuthority"] = "Isolated integration test",
            ["reviewedAt"] = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        AddStep(overrideFactorA, "DRYING", "RAW_PADDY", "DRIED_PADDY", "3", "3");
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-substance-factors", overrideFactorA);
        await f.AdoptPackAsync(packACode, packAId, overrideFactorIds: [overrideFactorAId]);
        await f.AdoptPackAsync(packACode, packAId, overrideFactorIds: []);

        var systemB = Relative(f, "20");
        systemB["laboratory"]![0]!["analyticalMethod"] = "OTHER_REVIEWED_METHOD";
        var selectedB = await f.PublishRuleAsync(systemB);
        await f.SelectAsync(sample, report, uncertainty: null);
        var result = ResultOf(await f.EvaluateAsync(sample.LotId), f.SubstanceId);
        Complete(result, 0.12m, 0.18m);
        Assert.Contains(result.GetProperty("rules").EnumerateArray(), x => x.GetProperty("id").GetGuid() == selectedB);
        Assert.DoesNotContain(result.GetProperty("rules").EnumerateArray(), x => x.GetProperty("id").GetGuid() == overrideFactorAId);
    }

    [Fact]
    public async Task Protected_adoptions_command_rejects_non_json_timestamps_without_poisoning_reads()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var sample = await SampleAsync(s, await s.ReceiptAsync("10"));
        var (_, report) = await f.ReportAsync(sample, [f.Result(uncertainty: null)]);
        var rule = Relative(f, "10");
        var packId = await f.PublishRuleAsync(rule, adopt: false);
        var adoption = AdoptionBody(s.OwnerId, rule["code"]!.GetValue<string>(), packId);
        var payload = StoredAdoption(adoption);
        payload["ReviewedAt"] = "yesterday";
        var error = await Assert.ThrowsAsync<PostgresException>(() => PublishStoredAdoption(s, payload));
        Assert.Equal(PostgresErrorCodes.InvalidParameterValue, error.SqlState);
        Assert.Empty((await GetAsync(s.Customer, "/api/residue-pack-adoptions")).GetProperty("items").EnumerateArray());
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-pack-adoptions", adoption);
        await f.SelectAsync(sample, report, uncertainty: null);
        Complete(ResultOf(await f.EvaluateAsync(sample.LotId), f.SubstanceId), 0.135m, 0.165m);
    }

    [Fact]
    public async Task Protected_adoptions_command_treats_case_variants_as_same_superseded_uuid()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var rule = Relative(f, "10");
        var packId = await f.PublishRuleAsync(rule, adopt: false);
        var code = rule["code"]!.GetValue<string>();
        var firstId = Guid.Parse("abcdefab-abcd-4abc-8abc-abcdefabcdef");
        var first = AdoptionBody(s.OwnerId, code, packId, id: firstId);
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-pack-adoptions", first);
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-pack-adoptions", AdoptionBody(s.OwnerId, code, packId, version: 2, supersedesId: firstId));
        var fork = StoredAdoption(AdoptionBody(s.OwnerId, code, packId, version: 3, supersedesId: firstId));
        fork["SupersedesId"] = firstId.ToString().ToUpperInvariant();
        var error = await Assert.ThrowsAsync<PostgresException>(() => PublishStoredAdoption(s, fork));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        var history = (await GetAsync(s.Customer, "/api/residue-pack-adoptions")).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(new[] { 1, 2 }, history.Select(x => x.GetProperty("versionNo").GetInt32()));
    }

    private static JsonObject AdoptionBody(Guid companyId, string packCode, Guid packVersionId,
        int version = 1, Guid? supersedesId = null, Guid? id = null) =>
        JsonSerializer.SerializeToNode(new
        {
            id = id ?? Guid.NewGuid(),
            companyId,
            packCode,
            packVersionId,
            versionNo = version,
            supersedesId,
            overrideFactorVersionIds = Array.Empty<Guid>(),
            effectiveFrom = DateTimeOffset.UtcNow.AddYears(-1),
            effectiveTo = (DateTimeOffset?)null,
            evidenceRef = Review,
            applicabilityStatement = Review,
            reviewedBy = "Synthetic reviewer",
            reviewAuthority = "Isolated integration test",
            reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        })!.AsObject();

    private static JsonObject StoredAdoption(JsonObject request) => JsonSerializer.SerializeToNode(
        JsonSerializer.Deserialize<ResiduePackAdoptionVersion>(request.ToJsonString(), new JsonSerializerOptions(JsonSerializerDefaults.Web)))!.AsObject();

    private static async Task PublishStoredAdoption(LedgerScenario scenario, JsonObject payload)
    {
        payload["PublishedBy"] = scenario.Accounts["customer"].User.Id;
        await using var connection = new NpgsqlConnection(scenario.Factory.RuntimeConnectionString);
        await connection.OpenAsync();
        await using (var clock = new NpgsqlCommand("SELECT clock_timestamp()", connection))
            payload["PublishedAt"] = new DateTimeOffset((DateTime)(await clock.ExecuteScalarAsync())!);
        await using var command = new NpgsqlCommand("SELECT grainledger.catalog_publish_residue_pack_adoption($1,$2)", connection);
        command.Parameters.AddWithValue(scenario.Accounts["customer"].User.Id);
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, payload.ToJsonString());
        await command.ExecuteNonQueryAsync();
    }

    private static JsonObject Relative(ResidueScenario scenario, string percent)
    {
        var rule = scenario.RuleBody("NUMERIC_RELATIVE_UNCERTAINTY");
        rule["laboratory"]![0]!["relativeUncertaintyPercent"] = percent;
        rule["laboratory"]![0]!["relativeUncertaintyAtZero"] = false;
        return rule;
    }
}
