using System.Net.Http.Json;
using System.Text.Json;
using GrainLedger.Api.Features.Catalogs;
using GrainLedger.Api.Features.Exports;
using Xunit;
using static GrainLedger.Api.IntegrationTests.LedgerScenario;

namespace GrainLedger.Api.IntegrationTests;

public sealed class ExportAcceptanceTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task AT02_same_stock_meets_one_market_limit_and_is_rejected_in_another()
    {
        using var f = await ContainerExecutionScenario.CreateAsync(factory, preBlended: true);
        var (marketId, commodityId) = await DestinationAsync(f);
        var strictMarket = await SendAsync(f.Stock.Admin, HttpMethod.Post, "/api/markets", new
        {
            code = $"M-{Guid.NewGuid():N}",
            name = "Synthetic stricter destination"
        });
        var strictMarketId = strictMarket.GetProperty("id").GetGuid();
        var cutoff = DateTimeOffset.UtcNow;
        const decimal strictLimit = 0.001m;
        var strictMrlId = await PublishMrlAsync(f, strictMarketId, commodityId, cutoff, strictLimit);
        await SendAsync(f.Stock.Customer, HttpMethod.Post, "/api/blend-assessment-policies",
            new PublishBlendAssessmentPolicyRequest(Guid.NewGuid(), strictMarketId, commodityId, 1,
                cutoff, null, [f.Residue.SubstanceId], "0.1", "AS_RECEIVED",
                [new PublishedQualityPropagationRule(f.QualityAttributeId, "%", "MASS_WEIGHTED_MEAN")],
                "Synthetic reviewed policy", "Synthetic reviewer", "Synthetic authority", cutoff.AddMinutes(-1)));

        var (passContainer, passPlan) = await ContainerExecutionScenario.CreatePlanAsync(f.Stock, f.Export,
            marketId, commodityId, f.QualityAttributeId, "10", "BLENDED_RICE");
        var (blockedContainer, blockedPlan) = await ContainerExecutionScenario.CreatePlanAsync(f.Stock, f.Export,
            strictMarketId, commodityId, f.QualityAttributeId, "10", "BLENDED_RICE");

        var pass = await ContainerExecutionScenario.PreviewAsync(f.Export, f.Stock.FacilityId, passContainer, passPlan);
        Assert.True(pass.GetProperty("canPropose").GetBoolean(), pass.GetRawText());
        Assert.Equal(f.LotId, Assert.Single(pass.GetProperty("selection").GetProperty("allocations").EnumerateArray())
            .GetProperty("lotId").GetGuid());
        var passMrlId = pass.GetProperty("evidence").GetProperty("applicableMrl").GetProperty("versionId").GetGuid();
        Assert.NotEqual(strictMrlId, passMrlId);

        var strictCandidates = await GetAsync(f.Export,
            $"/api/export-containers/{blockedContainer}/candidates?facilityId={f.Stock.FacilityId}&planId={blockedPlan}");
        var candidate = Assert.Single(strictCandidates.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("lotId").GetGuid() == f.LotId);
        var strictAssessment = await SendAsync(f.Export, HttpMethod.Post, $"/api/blend-plans/{blockedPlan}/residue-preview", new
        {
            facilityId = f.Stock.FacilityId,
            scopeRevision = strictCandidates.GetProperty("scopeRevision").GetString(),
            mode = "DIRECT_STOCK",
            selected = new[]
            {
                new
                {
                    lotId = f.LotId,
                    locationId = candidate.GetProperty("locationId").GetGuid(),
                    quantityKg = "10",
                    candidateRevision = candidate.GetProperty("candidateRevision").GetString()
                }
            },
            substanceIds = new[] { f.Residue.SubstanceId }
        });
        Assert.Equal(strictMrlId, strictAssessment.GetProperty("applicableMrl").GetProperty("versionId").GetGuid());
        var blocked = await ContainerExecutionScenario.PreviewAsync(f.Export, f.Stock.FacilityId, blockedContainer, blockedPlan);
        Assert.False(blocked.GetProperty("canPropose").GetBoolean(), blocked.GetRawText());
        Assert.Equal(JsonValueKind.Null, blocked.GetProperty("previewReference").ValueKind);
        var findings = strictAssessment.GetProperty("assessmentFindings");
        var finding = Assert.Single(findings.EnumerateArray(),
            x => x.GetProperty("code").GetString() == "RESIDUE_LIMIT");
        Assert.Equal("FAIL", finding.GetProperty("status").GetString());
        Assert.Equal(strictLimit * 0.9m, Decimal(finding.GetProperty("limit")));
        Assert.True(Decimal(finding.GetProperty("actual")) > Decimal(finding.GetProperty("limit")));
    }

    [Fact]
    public async Task AT05_closed_shipment_preserves_dossier_after_mrl_successor_and_stock_correction()
    {
        using var f = await ContainerExecutionScenario.CreateAsync(factory);
        var (marketId, commodityId) = await DestinationAsync(f);
        var container = (await f.Detail()).GetProperty("container");
        var loaded = await f.Post("loads", f.Load(container.GetProperty("version").GetInt32(), "10"));
        var metadata = await f.Post("metadata",
            new ContainerMetadataRequest(Guid.NewGuid(), loaded.GetProperty("version").GetInt32(), "SYNTHETIC-AT05", "SEAL-AT05"));
        var closed = await f.Post("close", new ContainerCloseRequest(Guid.NewGuid(), metadata.GetProperty("version").GetInt32()));
        Assert.Equal("CLOSED", closed.GetProperty("status").GetString());
        var dossier = await GetAsync(f.Stock.Customer, f.Route + "/dossier");
        var closedAt = dossier.GetProperty("closedAt").GetDateTimeOffset();
        var decisionRoute = $"/api/blend-plans/{f.PlanId}/decision";
        var originalDecision = await GetAsync(f.Export, decisionRoute);
        var oldMrl = await GetAsync(f.Export, ResolveUrl(marketId, commodityId, closedAt));
        var effectiveFrom = DateTimeOffset.UtcNow.AddMinutes(5);
        var successor = await PublishMrlAsync(f, marketId, commodityId, effectiveFrom, 0.001m);

        var source = Assert.Single(Lots(await f.Stock.ReceiptAsync("10")));
        var original = await f.Stock.CommitAsync(await f.Stock.DraftAsync("DRYING", [(source, "10")], [("DRIED_PADDY", "9")], "1"));
        var replacement = await f.Stock.DraftAsync("DRYING", [(source, "10")], [("DRIED_PADDY", "8")], "2");
        var correction = await f.Stock.CorrectionAsync(original, replacement);
        await SendAsync(f.Stock.Operator, HttpMethod.Post, $"/api/ledger/corrections/{correction}/commit",
            new { replacementOperationId = replacement.GetProperty("id").GetGuid() });
        Assert.Equal(0m, Quantity(await f.Stock.LotAsync(Output(original))));
        Assert.Equal(8m, Quantity(await f.Stock.LotAsync(Output(replacement))));

        var historicalMrl = await GetAsync(f.Export, ResolveUrl(marketId, commodityId, closedAt));
        Assert.Equal(oldMrl.GetProperty("id").GetGuid(), historicalMrl.GetProperty("id").GetGuid());
        var futureMrl = await GetAsync(f.Export, ResolveUrl(marketId, commodityId, effectiveFrom.AddSeconds(1)));
        Assert.Equal(successor, futureMrl.GetProperty("id").GetGuid());
        Assert.Equal(dossier.GetRawText(), (await GetAsync(f.Stock.Customer, f.Route + "/dossier")).GetRawText());
        Assert.Equal(originalDecision.GetRawText(), (await GetAsync(f.Export, decisionRoute)).GetRawText());
    }

    private static async Task<(Guid MarketId, Guid CommodityId)> DestinationAsync(ContainerExecutionScenario f)
    {
        var orderId = (await f.Detail()).GetProperty("container").GetProperty("orderId").GetGuid();
        var order = await GetAsync(f.Export, $"/api/export-orders/{orderId}");
        return (order.GetProperty("marketId").GetGuid(), order.GetProperty("commodityId").GetGuid());
    }

    private static async Task<Guid> PublishMrlAsync(ContainerExecutionScenario f, Guid marketId,
        Guid commodityId, DateTimeOffset effectiveFrom, decimal limitValue)
    {
        var admin = f.Stock.Admin;
        var units = await GetAsync(admin, "/api/measurement-units?q=MG%2FKG");
        if (!units.GetProperty("items").EnumerateArray().Any(x => x.GetProperty("code").GetString() == "MG/KG"))
            await SendAsync(admin, HttpMethod.Post, "/api/measurement-units", new
            {
                code = "MG/KG", name = "Milligram per kilogram", quantityKind = "RESIDUE_CONCENTRATION"
            });

        using var draft = await admin.PostAsJsonAsync("/api/mrl-versions", new
        {
            marketId, commodityId, effectiveFrom, sourceRef = "Synthetic acceptance limits"
        });
        Assert.True(draft.IsSuccessStatusCode, await draft.Content.ReadAsStringAsync());
        var version = await draft.Content.ReadFromJsonAsync<JsonElement>();
        var id = version.GetProperty("id").GetGuid();
        var route = $"/api/mrl-versions/{id}";
        using var put = new HttpRequestMessage(HttpMethod.Put, $"{route}/limits/{f.Residue.SubstanceId}")
        {
            Content = JsonContent.Create(new { limitValue, unit = "mg/kg" })
        };
        put.Headers.IfMatch.Add(draft.Headers.ETag!);
        using var limit = await admin.SendAsync(put);
        Assert.True(limit.IsSuccessStatusCode, await limit.Content.ReadAsStringAsync());
        using var publish = new HttpRequestMessage(HttpMethod.Post, $"{route}/publish");
        publish.Headers.IfMatch.Add(limit.Headers.ETag!);
        using var published = await admin.SendAsync(publish);
        Assert.True(published.IsSuccessStatusCode, await published.Content.ReadAsStringAsync());
        return id;
    }

    private static string ResolveUrl(Guid marketId, Guid commodityId, DateTimeOffset decisionAt) =>
        $"/api/mrl-versions/resolve?marketId={marketId}&commodityId={commodityId}" +
        $"&decisionAt={Uri.EscapeDataString(decisionAt.ToString("O"))}";
}
