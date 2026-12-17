using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GrainLedger.Api.Data;
using GrainLedger.Api.Features.Capture;
using GrainLedger.Api.Features.Catalogs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GrainLedger.Api.IntegrationTests;

public sealed class PreharvestReviewTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Favorable_review_allows_conditional_receipt_but_changed_spray_history_blocks_a_stale_review()
    {
        using var s = await LedgerScenario.CreateAsync(factory);
        var marketId = Guid.NewGuid();
        var substanceId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Markets.Add(new Market { Id = marketId, Code = $"TEST-{Guid.NewGuid():N}", Name = "Test destination" });
            db.ActiveSubstances.Add(new ActiveSubstance { Id = substanceId, Code = $"TEST-{Guid.NewGuid():N}", Name = "Test substance" });
            await db.SaveChangesAsync();
        }

        var policy = await s.Customer.PutAsJsonAsync("/api/preharvest/policy",
            new { requireReviewForProcurement = true, expectedVersion = 0 });
        Assert.Equal(HttpStatusCode.OK, policy.StatusCode);

        var missing = await s.Purchaser.PostAsJsonAsync("/api/procurements",
            s.ReceiptBody(Guid.NewGuid(), ["20"]));
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Equal("PREHARVEST_REVIEW_REQUIRED", await ErrorCodeAsync(missing));

        var review = await s.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new
        {
            plotSeasonId = s.PlotSeasonId, marketId, harvestOn = "2026-12-10",
            applicationHistoryComplete = true, useConditionsChecked = true,
            buyerRequirementsChecked = true, noSpraysConfirmed = true,
            disqualifyingConflict = false, evidenceRef = "Test field notebook",
            reason = "No application reported; conditional sampling only"
        });
        Assert.Equal(HttpStatusCode.Created, review.StatusCode);
        var reviewed = (await review.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!;
        Assert.Equal("ELIGIBLE_FOR_SAMPLING", reviewed.Status);

        var receiptBody = ReceiptBody(s, reviewed.Id);
        var receipt = await s.Purchaser.PostAsJsonAsync("/api/procurements", receiptBody);
        Assert.Equal(HttpStatusCode.Created, receipt.StatusCode);
        var created = (await receipt.Content.ReadFromJsonAsync<ProcurementResponse>(JsonOptions))!;
        Assert.Equal(reviewed.Id, Assert.Single(created.Items).PreharvestReviewId);
        Assert.Equal("PENDING_ARRIVAL", created.Status);
        var replay = await s.Purchaser.PostAsJsonAsync("/api/procurements", receiptBody);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(created.Id, (await replay.Content.ReadFromJsonAsync<ProcurementResponse>(JsonOptions))!.Id);

        var spray = await s.Purchaser.PostAsJsonAsync("/api/spray-declarations", new
        {
            deviceId = "preharvest-test", clientOperationId = Guid.NewGuid(),
            capturedAt = DateTimeOffset.UtcNow, payloadSchemaVersion = 2,
            payload = new { entityId = Guid.NewGuid(), plotSeasonId = s.PlotSeasonId,
                appliedOn = "2026-12-09", informationSource = "Updated farmer notebook",
                items = new[] { new { productName = "Test product", substanceId } } }
        });
        Assert.Equal(HttpStatusCode.Created, spray.StatusCode);
        var historicalReplay = await s.Purchaser.PostAsJsonAsync("/api/procurements", receiptBody);
        Assert.Equal(HttpStatusCode.OK, historicalReplay.StatusCode);

        var stale = await s.Purchaser.PostAsJsonAsync("/api/procurements",
            ReceiptBody(s, reviewed.Id));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("PREHARVEST_REVIEW_STALE", await ErrorCodeAsync(stale));
        var incompleteReview = await s.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new
        {
            plotSeasonId = s.PlotSeasonId, marketId, harvestOn = "2026-12-10",
            applicationHistoryComplete = true, useConditionsChecked = true,
            buyerRequirementsChecked = true, noSpraysConfirmed = false,
            disqualifyingConflict = false, evidenceRef = "Test field notebook",
            reason = "Substance identified but applied dose and treated area are missing"
        });
        Assert.Equal(HttpStatusCode.Created, incompleteReview.StatusCode);
        var incomplete = (await incompleteReview.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!;
        Assert.Equal("REVIEW_REQUIRED", incomplete.Status);
        Assert.Equal(1, incomplete.IncompleteSprayItemCount);
        using var checkScope = factory.Services.CreateScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await checkDb.Procurements.CountAsync(x => x.CompanyId == s.OwnerId));
    }

    private static object ReceiptBody(LedgerScenario s, Guid reviewId) => LedgerScenario.CaptureCommand(new
    {
        entityId = Guid.NewGuid(), farmerId = s.FarmerId, collectionSiteId = s.FacilityId,
        receivingLocationId = s.LocationId, commodityId = s.CatalogCommodityId,
        receivedAt = DateTimeOffset.UtcNow,
        items = new[] { new { itemId = Guid.NewGuid(), lineNo = 1,
            plotSeasonId = s.PlotSeasonId, measuredValue = "20", measuredUnit = "KG",
            moisturePercent = "22.5", lotId = Guid.NewGuid(), sourceLotId = Guid.NewGuid(),
            preharvestReviewId = reviewId, harvestedOn = "2026-12-10" } }
    }, 2);

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.TryGetProperty("code", out var code) ? code.GetString() : null;
    }
}
