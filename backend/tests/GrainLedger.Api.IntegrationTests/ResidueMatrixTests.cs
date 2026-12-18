using System.Net;
using System.Text.Json.Nodes;
using Xunit;
using static GrainLedger.Api.IntegrationTests.LedgerScenario;

namespace GrainLedger.Api.IntegrationTests;

public sealed class ResidueMatrixTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Invalid_later_step_rejects_entire_profile_and_stale_revision_preserves_history()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var factor = SystemFactorBody(s, f);
        var before = await GetAsync(s.Admin, "/api/residue-substance-factors");
        var invalid = (JsonObject)factor.DeepClone();
        invalid["steps"]![1]!["factorUpper"] = "-1";
        await RejectedAsync(s.Admin, HttpMethod.Post, "/api/residue-substance-factors", invalid, HttpStatusCode.BadRequest);
        Assert.Equal(before.GetRawText(), (await GetAsync(s.Admin, "/api/residue-substance-factors")).GetRawText());

        var id = factor["id"]!.GetValue<Guid>();
        await SendAsync(s.Admin, HttpMethod.Post, "/api/residue-substance-factors", factor);
        var revision = (JsonObject)factor.DeepClone();
        revision["id"] = Guid.NewGuid();
        revision["versionNo"] = 2;
        revision["supersedesId"] = id;
        revision["steps"]![1]!["factorUpper"] = "0.6";
        await SendAsync(s.Admin, HttpMethod.Post, "/api/residue-substance-factors", revision);
        var after = await GetAsync(s.Admin, "/api/residue-substance-factors");
        var stale = (JsonObject)revision.DeepClone();
        stale["id"] = Guid.NewGuid();
        stale["versionNo"] = 3;
        await RejectedAsync(s.Admin, HttpMethod.Post, "/api/residue-substance-factors", stale, HttpStatusCode.Conflict);
        Assert.Equal(after.GetRawText(), (await GetAsync(s.Admin, "/api/residue-substance-factors")).GetRawText());
    }

    [Theory]
    [InlineData("duplicate-method")]
    [InlineData("duplicate-path")]
    [InlineData("conditional-overlap")]
    [InlineData("different-anchor")]
    [InlineData("legacy-basis")]
    public async Task Ambiguous_or_legacy_profile_is_rejected_atomically(string invalid)
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        if (invalid == "duplicate-method")
        {
            await f.PublishRuleAsync(adopt: false);
            var methodId = await f.EnsureMethodAsync();
            var mp2Id = Guid.NewGuid();
            await SendAsync(s.Admin, HttpMethod.Post, "/api/residue-method-policies", new
            {
                id = mp2Id,
                methodId,
                methodCode = ResidueScenario.DefaultMethod,
                versionNo = 2,
                supersedesId = f.MethodPoliciesByCode[ResidueScenario.DefaultMethod].Id,
                numericInterpretationKind = "NUMERIC_ABSOLUTE_UNCERTAINTY",
                relativeUncertaintyAtZero = false,
                belowLimit = false,
                effectiveFrom = DateTimeOffset.UtcNow.AddYears(-1),
                evidenceRef = ResidueScenario.Review,
                note = "Second method policy version"
            });
            var beforePacks = await GetAsync(s.Admin, "/api/residue-packs");
            await RejectedAsync(s.Admin, HttpMethod.Post, "/api/residue-packs", new
            {
                id = Guid.NewGuid(),
                code = $"DUP-{Guid.NewGuid():N}",
                commodityId = s.CatalogCommodityId,
                versionNo = 1,
                massDefaultVersionId = f.MassDefaultId,
                methodPolicyVersionIds = new[] { f.MethodPoliciesByCode[ResidueScenario.DefaultMethod].Id, mp2Id },
                factorVersionIds = new[] { f.FactorId },
                asReceivedConfirmed = true,
                effectiveFrom = DateTimeOffset.UtcNow.AddYears(-1),
                evidenceRef = ResidueScenario.Review,
                applicabilityStatement = ResidueScenario.Review,
                reviewedBy = "Synthetic reviewer",
                reviewAuthority = "Isolated integration test",
                reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            }, HttpStatusCode.BadRequest);
            Assert.Equal(beforePacks.GetRawText(), (await GetAsync(s.Admin, "/api/residue-packs")).GetRawText());
            return;
        }

        var factor = SystemFactorBody(s, f);
        if (invalid is "duplicate-path" or "conditional-overlap")
        {
            var duplicate = factor["steps"]![0]!.DeepClone();
            duplicate["id"] = Guid.NewGuid();
            if (invalid == "conditional-overlap") duplicate["conditions"] = "Reviewed condition";
            factor["steps"]!.AsArray().Add(duplicate);
        }
        if (invalid == "different-anchor")
        {
            ResidueScenario.AddStep(factor, "MILLING", "DRIED_PADDY", "HEAD_RICE", semantics: "CUMULATIVE_CONCENTRATION", anchorStage: "RAW_PADDY");
            var duplicate = factor["steps"]![2]!.DeepClone();
            duplicate["id"] = Guid.NewGuid();
            duplicate["anchorStage"] = "DRIED_PADDY";
            factor["steps"]!.AsArray().Add(duplicate);
        }
        if (invalid == "legacy-basis") factor["inputBasis"] = "AS_RECEIVED";
        var before = await GetAsync(s.Admin, "/api/residue-substance-factors");
        await RejectedAsync(s.Admin, HttpMethod.Post, "/api/residue-substance-factors", factor, HttpStatusCode.BadRequest);
        Assert.Equal(before.GetRawText(), (await GetAsync(s.Admin, "/api/residue-substance-factors")).GetRawText());
    }

    [Fact]
    public async Task Publication_enforces_scope_and_company_visibility()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var systemFactor = SystemFactorBody(s, f);
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/residue-substance-factors", systemFactor, HttpStatusCode.Forbidden);
        var pack = f.RuleBody();
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/residue-packs", pack, HttpStatusCode.Forbidden);
        await f.PublishRuleAsync(pack, adopt: false);

        var own = SystemFactorBody(s, f);
        own["companyId"] = s.OwnerId;
        own["applicabilityStatement"] = ResidueScenario.Review;
        own["reviewedBy"] = "Synthetic reviewer";
        own["reviewAuthority"] = "Isolated integration test";
        own["reviewedAt"] = DateTimeOffset.UtcNow.AddMinutes(-1);
        await RejectedAsync(s.Admin, HttpMethod.Post, "/api/residue-substance-factors", own, HttpStatusCode.Forbidden);
        await RejectedAsync(s.ForeignCustomer, HttpMethod.Post, "/api/residue-substance-factors", own, HttpStatusCode.Forbidden);
        await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-substance-factors", own);
        var id = own["id"]!.GetValue<Guid>();
        Assert.Equal(id, (await GetAsync(s.Customer, $"/api/residue-substance-factors/{id}")).GetProperty("id").GetGuid());
        using var hidden = await s.ForeignCustomer.GetAsync($"/api/residue-substance-factors/{id}");
        Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
    }

    private static JsonObject SystemFactorBody(LedgerScenario s, ResidueScenario f)
    {
        var body = f.RuleBody();
        ResidueScenario.AddStep(body, "DRYING", "RAW_PADDY", "DRIED_PADDY");
        ResidueScenario.AddStep(body, "MILLING", "DRIED_PADDY", "HEAD_RICE", "0.5", "0.5");
        return new JsonObject
        {
            ["id"] = Guid.NewGuid(),
            ["companyId"] = null,
            ["commodityId"] = s.CatalogCommodityId,
            ["substanceId"] = f.SubstanceId,
            ["versionNo"] = 1,
            ["supersedesId"] = null,
            ["residueDefinition"] = "SYNTHETIC_ANALYTE",
            ["unit"] = "mg/kg",
            ["decimalPlaces"] = 12,
            ["steps"] = body["steps"]!.DeepClone(),
            ["massOverrides"] = new JsonArray(),
            ["asReceivedConfirmed"] = true,
            ["effectiveFrom"] = DateTimeOffset.UtcNow.AddYears(-1),
            ["effectiveTo"] = null,
            ["evidenceRef"] = ResidueScenario.Review,
            ["note"] = "Synthetic matrix factor"
        };
    }
}
