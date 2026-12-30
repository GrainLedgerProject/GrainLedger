using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GrainLedger.Api.Data;
using GrainLedger.Api.Features.Catalogs;
using GrainLedger.Api.Features.Exports;
using GrainLedger.Api.Features.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Npgsql;
using static GrainLedger.Api.IntegrationTests.LabReportTests;

namespace GrainLedger.Api.IntegrationTests;

internal sealed class ContainerExecutionScenario : IDisposable
{
    internal required LedgerScenario Stock { get; init; }
    internal required ResidueScenario Residue { get; init; }
    internal required HttpClient Export { get; init; }
    internal required Guid ActorId { get; init; }
    internal required Guid ContainerId { get; init; }
    internal required Guid PlanId { get; init; }
    internal required Guid ProposalId { get; init; }
    internal required Guid LotId { get; init; }
    internal required Guid SourceId { get; init; }
    internal SampleIdentity? SourceSample { get; init; }
    internal required Guid QualityAttributeId { get; init; }
    internal Guid LoadingLocationId { get; init; }
    internal string Route => $"/api/export-containers/{ContainerId}/execution";
    internal static async Task<ContainerExecutionScenario> CreateAsync(ApiFactory factory, bool preBlended = false, bool production = false,
        bool mixedStock = false, bool baggingRule = false, string sourceMass = "20", DateTimeOffset? mrlExpiresAt = null, DateTimeOffset? policyExpiresAt = null, bool riceOrder = false, bool verifySourceLabGate = false,
        bool distinctFarmers = false, bool keepLabMissing = false)
    {
        var stock = await LedgerScenario.CreateAsync(factory);
        var residue = await ResidueScenario.CreateAsync(stock);
        var receipt = await stock.ReceiptAsync(sourceMass);
        var headMass = (decimal.Parse(sourceMass, System.Globalization.CultureInfo.InvariantCulture) / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var blendMass = sourceMass;
        var sample = await SampleAsync(stock, receipt);
        var report = verifySourceLabGate || keepLabMissing ? default : (await residue.ReportAsync(sample)).Report;
        var profile = residue.RuleBody();
        ResidueScenario.AddStep(profile, "DRYING", "RAW_PADDY", "DRIED_PADDY");
        ResidueScenario.AddStep(profile, "MILLING", "DRIED_PADDY", "HEAD_RICE", "0.5", "0.5");
        ResidueScenario.AddStep(profile, "MILLING", "DRIED_PADDY", "BROKEN_RICE", "0.5", "0.5");
        ResidueScenario.AddStep(profile, "BLENDING", "HEAD_RICE", "BLENDED_RICE");
        if (baggingRule)
        {
            ResidueScenario.AddStep(profile, "BAGGING", "HEAD_RICE", "BAGGED_RICE");
            ResidueScenario.AddStep(profile, "BAGGING", "BLENDED_RICE", "BAGGED_RICE");
            foreach (var step in profile["steps"]!.AsArray().Where(x => x!["process"]!.GetValue<string>() == "BAGGING"))
                step!["outputFraction"] = step["inputStage"]!.GetValue<string>();
        }
        if (mixedStock || baggingRule)
        {
            foreach (var stage in new[] { "HEAD_RICE", "BLENDED_RICE" })
            {
                ResidueScenario.AddStep(profile, "CUSTODY_INGRESS", stage, stage);
                ResidueScenario.AddStep(profile, "CUSTODY_WITHDRAW", stage, stage);
            }
        }
        await residue.PublishRuleAsync(profile);
        if (!verifySourceLabGate && !keepLabMissing) await residue.SelectAsync(sample, report);
        var dried = LedgerScenario.Output(await stock.CommitAsync(await stock.DraftAsync("DRYING", [(sample.LotId, sourceMass)], [("DRIED_PADDY", sourceMass)])));
        var lot = LedgerScenario.Output(await stock.CommitAsync(await stock.DraftAsync("MILLING", [(dried, sourceMass)], [("HEAD_RICE", headMass), ("BROKEN_RICE", headMass)])));
        Guid? secondInput = null;
        if (preBlended || production)
        {
            var secondReceipt = distinctFarmers
                ? await stock.ReceiptFromNewFarmerAsync(sourceMass)
                : await stock.ReceiptAsync(sourceMass);
            var secondSample = await SampleAsync(stock, secondReceipt);
            var (_, secondReport) = await residue.ReportAsync(secondSample);
            await residue.SelectAsync(secondSample, secondReport);
            var secondDried = LedgerScenario.Output(await stock.CommitAsync(await stock.DraftAsync("DRYING", [(secondSample.LotId, sourceMass)], [("DRIED_PADDY", sourceMass)])));
            var secondHead = LedgerScenario.Output(await stock.CommitAsync(await stock.DraftAsync("MILLING", [(secondDried, sourceMass)], [("HEAD_RICE", headMass), ("BROKEN_RICE", headMass)])));
            var compatibility = await residue.BlendCompatibilityAsync("HEAD_RICE");
            if (production)
            {
                secondInput = secondHead;
                await LedgerScenario.SendAsync(stock.Manager, HttpMethod.Post, "/api/ledger/planning-yield-rules", new
                {
                    id = Guid.NewGuid(), facilityId = stock.FacilityId, compatibilityPolicyId = compatibility.GetProperty("id").GetGuid(),
                    versionNo = 1, outputFraction = "1", effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1), effectiveTo = (DateTimeOffset?)null,
                    evidenceId = stock.EvidenceId, reviewedBy = "Synthetic manager", reviewAuthority = "Isolated container production test",
                    reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                });
            }
            if (!production) lot = LedgerScenario.Output(await stock.CommitAsync(await stock.DraftAsync("BLENDING", [(lot, headMass), (secondHead, headMass)], [("BLENDED_RICE", blendMass)])));
        }
        var loadingLocation = stock.LocationId;
        if (mixedStock)
        {
            loadingLocation = Guid.NewGuid();
            await LedgerScenario.SendAsync(stock.Admin, HttpMethod.Post, "/api/ledger/locations", new { id = loadingLocation, facilityId = stock.FacilityId, name = "Synthetic container pool", kind = "STORE", mixedBulk = true });
            await LedgerScenario.SendAsync(stock.Admin, HttpMethod.Post, "/api/ledger/mixed-bulk-policies", new { id = Guid.NewGuid(), locationId = loadingLocation, ownerId = stock.OwnerId, commodityId = stock.CommodityId,
                stage = preBlended ? "BLENDED_RICE" : "HEAD_RICE", productIdentity = preBlended ? "BLENDED_RICE" : "HEAD_RICE", effectiveFrom = DateTimeOffset.UtcNow.AddDays(-1), evidenceId = stock.EvidenceId, identityScopeConfirmed = true });
            var moved = await LedgerScenario.SendAsync(stock.Operator, HttpMethod.Post, "/api/ledger/transfers", new { id = Guid.NewGuid(), lotId = lot, fromLocationId = stock.LocationId, toLocationId = loadingLocation,
                quantityKg = preBlended ? blendMass : headMass, occurredAt = DateTimeOffset.UtcNow.AddMinutes(-1) });
            lot = moved.GetProperty("currentPoolLotId").GetGuid();
        }
        var market = Guid.NewGuid(); var attribute = Guid.NewGuid(); var mrl = Guid.NewGuid();
        var assessmentCommodity = stock.CatalogCommodityId;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (riceOrder)
            {
                var rice = await db.Commodities.SingleOrDefaultAsync(x => x.Code == "RICE");
                if (rice is null)
                {
                    rice = new Commodity { Id = Guid.NewGuid(), Code = "RICE", Name = "Rice" };
                    db.Commodities.Add(rice);
                }
                assessmentCommodity = rice.Id;
            }
            db.Markets.Add(new Market { Id = market, Code = "M" + market.ToString("N"), Name = "Synthetic container market" });
            db.QualityAttributes.Add(new QualityAttribute { Id = attribute, Code = "Q" + attribute.ToString("N"), Name = "Synthetic quality", Unit = "%" });
            db.MrlVersions.Add(new MrlVersion
            {
                Id = mrl,
                MarketId = market,
                CommodityId = assessmentCommodity,
                VersionNo = 1,
                Status = "PUBLISHED",
                SourceRef = "Synthetic legal reference",
                PublishedBy = stock.Accounts["customer"].User.Id,
                PublishedAt = DateTimeOffset.UtcNow.AddMinutes(-3),
                EffectiveFrom = DateTimeOffset.UtcNow.AddMinutes(-2),
                EffectiveTo = mrlExpiresAt
            });
            await db.SaveChangesAsync();
            db.MrlLimits.Add(new MrlLimit { Id = Guid.NewGuid(), MrlVersionId = mrl, SubstanceId = residue.SubstanceId, LimitValue = 1m, Unit = "mg/kg" });
            await db.SaveChangesAsync();
        }
        foreach (var qualityLot in secondInput is Guid other ? new[] { lot, other } : new[] { lot })
        await LedgerScenario.SendAsync(stock.Operator, HttpMethod.Post, "/api/ledger/planning-quality-observations", new
        {
            id = Guid.NewGuid(),
            ownerId = stock.OwnerId,
            facilityId = stock.FacilityId,
            lotId = qualityLot,
            attributeId = attribute,
            versionNo = 1,
            measuredValue = "13",
            unit = "%",
            measuredAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            evidenceId = stock.EvidenceId,
            reportReference = "SYNTHETIC-QC",
            reviewedBy = "Synthetic reviewer",
            reviewAuthority = "Synthetic authority",
            reviewedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            subjectConfirmed = true
        });
        await LedgerScenario.SendAsync(stock.Customer, HttpMethod.Post, "/api/blend-assessment-policies", new PublishBlendAssessmentPolicyRequest(
            Guid.NewGuid(), market, assessmentCommodity, 1, DateTimeOffset.UtcNow.AddMinutes(-1), policyExpiresAt, [residue.SubstanceId], "0.1", "AS_RECEIVED",
            [new PublishedQualityPropagationRule(attribute, "%", "MASS_WEIGHTED_MEAN")], "Synthetic reviewed policy", "Synthetic reviewer", "Synthetic authority", DateTimeOffset.UtcNow.AddMinutes(-2)));
        var (user, session) = await factory.SeedUserAsync(Roles.ExportStaff, stock.OwnerId);
        var export = factory.CreateRealCookieClient(user, session); await LedgerScenario.CsrfAsync(export);
        var (cid, pid) = await CreatePlanAsync(stock, export, market, assessmentCommodity, attribute,
            production ? "20" : "10", preBlended || production ? "BLENDED_RICE" : "HEAD_RICE");
        var preview = await PreviewAsync(export, stock.FacilityId, cid, pid);
        if (verifySourceLabGate || keepLabMissing)
        {
            Assert.False(preview.GetProperty("canPropose").GetBoolean());
            Assert.Equal(JsonValueKind.Null, preview.GetProperty("previewReference").ValueKind);
            Assert.Contains(preview.GetProperty("inputResidueExclusions").EnumerateArray(),
                exclusion => exclusion.GetProperty("lotId").GetGuid() == lot &&
                    exclusion.GetProperty("code").GetString() == "SOURCE_LAB_REQUIRED");
            var blockedDraft = await LedgerScenario.GetAsync(export, $"/api/blend-plans/{pid}");
            Assert.False(blockedDraft.GetProperty("hasProposal").GetBoolean());
            Assert.Equal(decimal.Parse(headMass, System.Globalization.CultureInfo.InvariantCulture),
                LedgerScenario.Quantity(await stock.LotAsync(lot)));

            if (keepLabMissing) return Fixture(Guid.Empty);
            var (_, reviewedReport) = await residue.ReportAsync(sample);
            await residue.SelectAsync(sample, reviewedReport);
            preview = await PreviewAsync(export, stock.FacilityId, cid, pid);
        }
        Assert.Equal("PASS", preview.GetProperty("assessmentStatus").GetString());
        var proposal = await LedgerScenario.SendAsync(export, HttpMethod.Post, $"/api/blend-plans/{pid}/propose", new ProposeBlendPlanRequest(Guid.NewGuid(), preview.GetProperty("previewReference").GetGuid()));
        var prop = proposal.GetProperty("id").GetGuid();
        await LedgerScenario.SendAsync(stock.Customer, HttpMethod.Post, $"/api/blend-plans/{pid}/approve", new ApproveBlendPlanRequest(Guid.NewGuid(), prop, 0));
        return Fixture(prop);

        ContainerExecutionScenario Fixture(Guid proposalId) => new() { Stock = stock, Residue = residue, Export = export, ActorId = user.Id, ContainerId = cid, PlanId = pid, ProposalId = proposalId, LotId = lot, SourceId = sample.LotId, SourceSample = sample, QualityAttributeId = attribute, LoadingLocationId = loadingLocation };
    }
    internal static async Task<(Guid ContainerId, Guid PlanId)> CreatePlanAsync(LedgerScenario stock,
        HttpClient export, Guid marketId, Guid commodityId, Guid qualityAttributeId, string targetMassKg, string targetProduct)
    {
        var order = await LedgerScenario.SendAsync(export, HttpMethod.Post, "/api/export-orders", new
        {
            operationId = Guid.NewGuid(),
            marketId = marketId,
            commodityId = commodityId,
            requiredRiceVarietyId = stock.RiceVarietyId, requiredMass = targetMassKg,
            unit = "KG",
            shippingFrom = "2026-11-10",
            shippingTo = "2026-11-20",
            limits = new[] { new { attributeId = qualityAttributeId, minValue = (string?)null, maxValue = "14" } },
            containers = new[] { new { targetMass = targetMassKg, unit = "KG" } }
        });
        var containers = await LedgerScenario.GetAsync(export, $"/api/export-orders/{order.GetProperty("id").GetGuid()}/containers");
        var container = Assert.Single(containers.GetProperty("items").EnumerateArray()); var cid = container.GetProperty("id").GetGuid();
        var draft = await LedgerScenario.SendAsync(export, HttpMethod.Post, $"/api/export-containers/{cid}/blend-plans/drafts", new CreateBlendPlanDraftRequest(
            Guid.NewGuid(), order.GetProperty("version").GetInt32(), container.GetProperty("version").GetInt32(), targetProduct));
        return (cid, draft.GetProperty("id").GetGuid());
    }

    internal static async Task<JsonElement> PreviewAsync(HttpClient export, Guid facilityId, Guid containerId, Guid planId)
    {
        var candidates = await LedgerScenario.GetAsync(export, $"/api/export-containers/{containerId}/candidates?facilityId={facilityId}&planId={planId}");
        return await LedgerScenario.SendAsync(export, HttpMethod.Post, $"/api/blend-plans/{planId}/preview",
            new PreviewBlendPlanRequest(facilityId, candidates.GetProperty("scopeRevision").GetString()!));
    }

    internal ActualLoadRequest Load(int version, string kg)
    {
        // Match the timestamp authority used by the loading endpoint, even when
        // the Windows host and Docker clocks differ by a few milliseconds.
        using var connection = new NpgsqlConnection(Stock.Factory.OwnerConnectionString);
        connection.Open();
        using var command = new NpgsqlCommand("SELECT clock_timestamp()", connection);
        var at = new DateTimeOffset((DateTime)command.ExecuteScalar()!);
        return new(Guid.NewGuid(), version, ProposalId, 1, at, [new(LotId, LoadingLocationId, kg)]);
    }
    internal Task<JsonElement> Detail() => LedgerScenario.GetAsync(Export, Route);
    internal Task<JsonElement> Post(string action, object request) => LedgerScenario.SendAsync(Export, HttpMethod.Post, Route + "/" + action, request);
    public void Dispose() { Export.Dispose(); Stock.Dispose(); }
}
