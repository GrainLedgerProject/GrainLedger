using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GrainLedger.Api.Data;
using GrainLedger.Api.Features.Capture;
using GrainLedger.Api.Features.Catalogs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace GrainLedger.Api.IntegrationTests;

public sealed class PreharvestReviewTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Quick_check_reuses_plot_market_and_crop_calendar_or_explains_missing_data()
    {
        using var s = await LedgerScenario.CreateAsync(factory);
        var path = "/api/preharvest/quick-check";
        var missingMarket = await s.Purchaser.PostAsJsonAsync(path, new { plotSeasonId = s.PlotSeasonId });
        Assert.Equal(HttpStatusCode.OK, missingMarket.StatusCode);
        Assert.Equal("REVIEW_REQUIRED", (await missingMarket.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        var marketId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Markets.Add(new Market { Id = marketId, Code = $"QUICK-{Guid.NewGuid():N}", Name = "Quick check market" });
            (await db.PlotSeasons.SingleAsync(x => x.Id == s.PlotSeasonId)).TargetMarketId = marketId;
            await db.SaveChangesAsync();
        }
        var missingDate = await s.Purchaser.PostAsJsonAsync(path, new { plotSeasonId = s.PlotSeasonId });
        Assert.Equal(HttpStatusCode.OK, missingDate.StatusCode);
        Assert.Contains("crop calendar", (await missingDate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("findings")[0].GetString());

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.CropMilestones.Add(new CropMilestone { Id = Guid.NewGuid(), CompanyId = s.OwnerId,
                PlotSeasonId = s.PlotSeasonId, Kind = "PLANNED_HARVEST", Revision = 1,
                Date = new DateOnly(2026, 12, 20), RecordedBy = s.Accounts["purchaser"].User.Id,
                RecordedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var checkedResponse = await s.Purchaser.PostAsJsonAsync(path, new { plotSeasonId = s.PlotSeasonId });
        Assert.Equal(HttpStatusCode.Created, checkedResponse.StatusCode);
        var checkedReview = (await checkedResponse.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!;
        Assert.Equal(marketId, checkedReview.MarketId);
        Assert.Equal(new DateOnly(2026, 12, 20), checkedReview.HarvestOn);
        Assert.Equal("REVIEW_REQUIRED", checkedReview.Status);
        Assert.Contains(checkedReview.Findings, finding => finding.Contains("No Farmer declaration"));
    }

    [Fact]
    public async Task Actual_harvest_discrepancy_requires_confirmation_and_a_fresh_review_for_the_receipt_date()
    {
        using var s = await LedgerScenario.CreateAsync(factory);
        var marketId = Guid.NewGuid();
        var substanceId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Markets.Add(new Market { Id = marketId, Code = $"HARV-{Guid.NewGuid():N}", Name = "Harvest test market" });
            db.ActiveSubstances.Add(new ActiveSubstance { Id = substanceId,
                Code = $"HARV-{Guid.NewGuid():N}", Name = "Harvest test substance" });
            (await db.PlotSeasons.SingleAsync(x => x.Id == s.PlotSeasonId)).TargetMarketId = marketId;
            db.CropMilestones.Add(new CropMilestone { Id = Guid.NewGuid(), CompanyId = s.OwnerId,
                PlotSeasonId = s.PlotSeasonId, Kind = "HARVEST_REPORTED", Revision = 1,
                Date = new DateOnly(2026, 12, 11), RecordedBy = s.Accounts["purchaser"].User.Id,
                RecordedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var spray = await s.Purchaser.PostAsJsonAsync("/api/spray-declarations", new
        {
            deviceId = "harvest-discrepancy-test", clientOperationId = Guid.NewGuid(),
            capturedAt = DateTimeOffset.UtcNow, payloadSchemaVersion = 2,
            payload = new { entityId = Guid.NewGuid(), plotSeasonId = s.PlotSeasonId,
                appliedOn = "2026-12-08", informationSource = "Farmer field notebook",
                treatedAreaHa = "1", items = new[] { new { productName = "Harvest test product",
                    substanceId, appliedAmount = "0.5", appliedUnit = "L" } } }
        });
        Assert.Equal(HttpStatusCode.Created, spray.StatusCode);
        var rule = await s.Customer.PostAsJsonAsync("/api/preharvest/use-rules", new
        {
            marketId, substanceId, productName = "Harvest test product", productUnit = "L",
            maxAmountPerHa = 1m, minimumDaysBeforeHarvest = 2, decision = "ALLOWED",
            sourceReference = "Test product label", effectiveFrom = "2026-01-01", effectiveTo = "2026-12-31"
        });
        Assert.Equal(HttpStatusCode.Created, rule.StatusCode);

        var missingConfirmation = await s.Purchaser.PostAsJsonAsync("/api/preharvest/quick-check",
            new { plotSeasonId = s.PlotSeasonId, harvestOn = "2026-12-10" });
        Assert.Equal(HttpStatusCode.OK, missingConfirmation.StatusCode);
        Assert.Equal("REVIEW_REQUIRED",
            (await missingConfirmation.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        var wrongSource = await s.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new
        {
            plotSeasonId = s.PlotSeasonId, marketId, harvestOn = "2026-12-10",
            harvestDateSource = "Farmer-reported harvest in crop calendar",
            evidenceRef = "Signed field note", reason = "Purchasing checked the actual date"
        });
        Assert.Equal(HttpStatusCode.Conflict, wrongSource.StatusCode);
        Assert.Equal("HARVEST_DISCREPANCY_CONFIRMATION_REQUIRED", await ErrorCodeAsync(wrongSource));

        var checkedResponse = await s.Purchaser.PostAsJsonAsync("/api/preharvest/quick-check",
            new { plotSeasonId = s.PlotSeasonId, harvestOn = "2026-12-10",
                reason = "Farmer confirmed the actual date to Purchasing at collection" });
        Assert.Equal(HttpStatusCode.Created, checkedResponse.StatusCode);
        var reviewed = (await checkedResponse.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!;
        Assert.Equal("ELIGIBLE_FOR_SAMPLING", reviewed.Status);
        Assert.Equal(new DateOnly(2026, 12, 10), reviewed.HarvestOn);
        Assert.Equal("Purchasing-confirmed actual harvest", reviewed.HarvestDateSource);
        Assert.Equal("", reviewed.EvidenceRef);

        var tooEarly = await s.Purchaser.PostAsJsonAsync("/api/preharvest/quick-check",
            new { plotSeasonId = s.PlotSeasonId, harvestOn = "2026-12-09",
                reason = "Actual harvest was earlier than Farmer reported" });
        Assert.Equal(HttpStatusCode.Created, tooEarly.StatusCode);
        Assert.Equal("INELIGIBLE",
            (await tooEarly.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!.Status);

        var wrongReceiptDate = await s.Purchaser.PostAsJsonAsync("/api/procurements",
            ReceiptBody(s, reviewed.Id, "2026-12-11"));
        Assert.Equal(HttpStatusCode.Conflict, wrongReceiptDate.StatusCode);
        Assert.Equal("PREHARVEST_REVIEW_REQUIRED", await ErrorCodeAsync(wrongReceiptDate));
        var receipt = await s.Purchaser.PostAsJsonAsync("/api/procurements",
            ReceiptBody(s, reviewed.Id, "2026-12-10"));
        Assert.Equal(HttpStatusCode.Created, receipt.StatusCode);
        Assert.Equal(reviewed.Id,
            Assert.Single((await receipt.Content.ReadFromJsonAsync<ProcurementResponse>(JsonOptions))!.Items).PreharvestReviewId);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.CropMilestones.Add(new CropMilestone { Id = Guid.NewGuid(), CompanyId = s.OwnerId,
                PlotSeasonId = s.PlotSeasonId, Kind = "HARVEST_REPORTED", Revision = 2,
                Date = new DateOnly(2026, 12, 12), RecordedBy = s.Accounts["purchaser"].User.Id,
                RecordedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var stale = await s.Purchaser.PostAsJsonAsync("/api/procurements",
            ReceiptBody(s, reviewed.Id, "2026-12-10"));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("PREHARVEST_REVIEW_STALE", await ErrorCodeAsync(stale));
        var listed = await s.Purchaser.GetFromJsonAsync<JsonElement>(
            $"/api/preharvest/reviews?plotSeasonId={s.PlotSeasonId}");
        var staleReview = listed.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("id").GetGuid() == reviewed.Id);
        Assert.Equal("REVIEW_REQUIRED", staleReview.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Mixed_product_is_one_application_with_two_substances_and_one_product_amount()
    {
        using var s = await LedgerScenario.CreateAsync(factory);
        var marketId = Guid.NewGuid();
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Markets.Add(new Market { Id = marketId, Code = $"TEST-{Guid.NewGuid():N}", Name = "Test destination" });
            db.ActiveSubstances.AddRange(
                new ActiveSubstance { Id = first, Code = $"TEST-{Guid.NewGuid():N}", Name = "Ingredient A" },
                new ActiveSubstance { Id = second, Code = $"TEST-{Guid.NewGuid():N}", Name = "Ingredient B" });
            await db.SaveChangesAsync();
        }
        var declarationId = Guid.NewGuid();
        var response = await s.Purchaser.PostAsJsonAsync("/api/spray-declarations", new
        {
            deviceId = "mixed-product-test", clientOperationId = Guid.NewGuid(), capturedAt = DateTimeOffset.UtcNow,
            payloadSchemaVersion = 2,
            payload = new { entityId = declarationId, plotSeasonId = s.PlotSeasonId, appliedOn = "2026-12-08",
                informationSource = "Farmer notebook", treatedAreaHa = "2",
                items = new[] { new { productName = "Mixed product", substanceId = (Guid?)null,
                    appliedAmount = "0.6", appliedUnit = "L", ingredients = new[] {
                        new { substanceId = first, labelConcentration = "200", labelConcentrationUnit = "G/L" },
                        new { substanceId = second, labelConcentration = "125", labelConcentrationUnit = "G/L" } } } } }
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<SprayDeclarationResponse>(JsonOptions))!;
        var product = Assert.Single(created.Items);
        Assert.Equal("0.6", product.AppliedAmount);
        Assert.Equal(2, product.Ingredients!.Count);
        var readBack = await s.Purchaser.GetFromJsonAsync<SprayDeclarationResponse>($"/api/spray-declarations/{declarationId}", JsonOptions);
        Assert.Equal("0.6", Assert.Single(readBack!.Items).AppliedAmount);
        Assert.Equal(2, Assert.Single(readBack.Items).Ingredients!.Count);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(1, await db.SprayItems.CountAsync(x => x.DeclarationId == declarationId));
            Assert.Equal(2, await db.SprayItemIngredients.CountAsync(x => x.SprayItemId == product.Id));
        }
        foreach (var substanceId in new[] { first, second })
        {
            var rule = await s.Customer.PostAsJsonAsync("/api/preharvest/use-rules", new {
                marketId, substanceId, productName = "Mixed product", productUnit = "L",
                maxAmountPerHa = 0.3m, minimumDaysBeforeHarvest = 10, decision = "ALLOWED",
                sourceReference = "Reviewed test label", effectiveFrom = "2026-01-01", effectiveTo = "2026-12-31" });
            Assert.Equal(HttpStatusCode.Created, rule.StatusCode);
        }
        var review = await s.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new {
            plotSeasonId = s.PlotSeasonId, marketId, harvestOn = "2026-12-20",
            harvestDateSource = "Farmer estimate", evidenceRef = "Test field notebook", reason = "Mixed product reviewed" });
        Assert.Equal(HttpStatusCode.Created, review.StatusCode);
        var result = (await review.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!;
        Assert.Equal("ELIGIBLE_FOR_SAMPLING", result.Status);
        var earlyReview = await s.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new {
            plotSeasonId = s.PlotSeasonId, marketId, harvestOn = "2026-12-15",
            harvestDateSource = "Farmer calendar", evidenceRef = "Test field notebook", reason = "Harvest before minimum interval" });
        Assert.Equal(HttpStatusCode.Created, earlyReview.StatusCode);
        var earlyResult = (await earlyReview.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!;
        Assert.Equal("INELIGIBLE", earlyResult.Status);
        Assert.Contains(earlyResult.Findings, finding => finding.Contains("before the reviewed minimum interval"));
    }

    [Fact]
    public async Task Farmer_no_spray_requires_purchasing_acceptance_before_sampling_eligibility()
    {
        using var s = await LedgerScenario.CreateAsync(factory);
        var marketId = Guid.NewGuid();
        var (farmerUser, session) = await factory.SeedUserAsync(GrainLedger.Api.Features.Identity.Roles.Farmer, null);
        using var farmerClient = factory.CreateRealCookieClient(farmerUser, session);
        await LedgerScenario.CsrfAsync(farmerClient);
        var assignmentId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var linkId = Guid.NewGuid();
            db.Markets.Add(new Market { Id = marketId, Code = $"TEST-{Guid.NewGuid():N}", Name = "Test market" });
            db.Set<FarmerAccessLink>().Add(new FarmerAccessLink { Id = linkId, CompanyId = s.OwnerId,
                FarmerId = s.FarmerId, UserId = farmerUser.Id, GrantedBy = s.Accounts["purchaser"].User.Id,
                GrantedAt = DateTimeOffset.UtcNow });
            db.Set<FarmerPlotSeasonAssignment>().Add(new FarmerPlotSeasonAssignment { Id = assignmentId,
                CompanyId = s.OwnerId, AccessLinkId = linkId, PlotSeasonId = s.PlotSeasonId,
                StartsOn = new DateOnly(2026, 1, 1),
                EndsOn = DateOnly.FromDateTime(factory.Clock.GetUtcNow().ToOffset(TimeSpan.FromHours(7)).DateTime).AddDays(1),
                AssignedBy = s.Accounts["purchaser"].User.Id, AssignedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var draftResponse = await farmerClient.PostAsJsonAsync("/api/farmer/me/spray-submissions",
            LedgerScenario.CaptureCommand(new { assignmentId, appliedOn = "2026-12-09",
                noSpraysConfirmed = true, evidenceRef = "Farmer signed field notebook", items = Array.Empty<object>() }));
        Assert.Equal(HttpStatusCode.OK, draftResponse.StatusCode);
        var draft = await draftResponse.Content.ReadFromJsonAsync<FarmerSpraySubmission>(JsonOptions);
        Assert.NotNull(draft);
        var pendingReview = await s.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new
        {
            plotSeasonId = s.PlotSeasonId, marketId, harvestOn = "2026-12-12",
            harvestDateSource = "Farmer estimate 2026-12-09", evidenceRef = "Field notebook",
            reason = "Awaiting Farmer declaration acceptance"
        });
        Assert.Equal("REVIEW_REQUIRED", (await pendingReview.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!.Status);
        var submit = await farmerClient.PostAsJsonAsync($"/api/farmer/me/spray-submissions/{draft.Id}/submit",
            new { deviceId = "test", clientOperationId = Guid.NewGuid(), capturedAt = DateTimeOffset.UtcNow,
                expectedVersion = draft.Version, payload = new { } });
        Assert.Equal(HttpStatusCode.OK, submit.StatusCode);
        var submitted = await submit.Content.ReadFromJsonAsync<FarmerSpraySubmission>(JsonOptions);
        Assert.NotNull(submitted);
        var accept = await s.Purchaser.PostAsJsonAsync($"/api/farmer-spray-reviews/{draft.Id}/decisions",
            new { deviceId = "test", clientOperationId = Guid.NewGuid(), capturedAt = DateTimeOffset.UtcNow,
                expectedVersion = submitted.Version, payload = new { action = "ACCEPT_NEW",
                    reason = "Checked Farmer no-spray statement" } });
        Assert.Equal(HttpStatusCode.OK, accept.StatusCode);
        var accepted = await accept.Content.ReadFromJsonAsync<FarmerSpraySubmission>(JsonOptions);
        Assert.Equal("ACCEPTED", accepted!.Status);
        Assert.Null(accepted.OfficialDeclarationId);
        var review = await s.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new
        {
            plotSeasonId = s.PlotSeasonId, marketId, harvestOn = "2026-12-12",
            harvestDateSource = "Farmer estimate 2026-12-09", evidenceRef = "Field notebook",
            reason = "Accepted Farmer no-spray declaration"
        });
        var result = (await review.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!;
        Assert.Equal("ELIGIBLE_FOR_SAMPLING", result.Status);
        Assert.True(result.NoSpraysConfirmed);
    }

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
            (await db.PlotSeasons.SingleAsync(x => x.Id == s.PlotSeasonId)).TargetMarketId = marketId;
            await db.SaveChangesAsync();
        }

        var policy = await s.Customer.PutAsJsonAsync("/api/preharvest/policy",
            new { requireReviewForProcurement = true, expectedVersion = 0 });
        Assert.Equal(HttpStatusCode.OK, policy.StatusCode);

        var missing = await s.Purchaser.PostAsJsonAsync("/api/procurements",
            s.ReceiptBody(Guid.NewGuid(), ["20"]));
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Equal("PREHARVEST_REVIEW_REQUIRED", await ErrorCodeAsync(missing));

        var noSprayReview = await s.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new
        {
            plotSeasonId = s.PlotSeasonId, marketId, harvestOn = "2026-12-10",
            harvestDateSource = "Farmer estimate recorded 2026-12-01",
            applicationHistoryComplete = true, useConditionsChecked = true,
            buyerRequirementsChecked = true, noSpraysConfirmed = true,
            disqualifyingConflict = false, evidenceRef = "Test field notebook",
            reason = "No application reported; conditional sampling only"
        });
        Assert.Equal(HttpStatusCode.Created, noSprayReview.StatusCode);
        var unverified = (await noSprayReview.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!;
        Assert.Equal("REVIEW_REQUIRED", unverified.Status);
        Assert.False(unverified.NoSpraysConfirmed);

        // Historical reviews may have been stored as eligible before a spray record was required.
        await using (var owner = new NpgsqlConnection(factory.OwnerConnectionString))
        {
            await owner.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE grainledger.capture_preharvest_reviews SET status = 'ELIGIBLE_FOR_SAMPLING' WHERE id = @id", owner);
            command.Parameters.AddWithValue("id", unverified.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        var legacyReceipt = await s.Purchaser.PostAsJsonAsync("/api/procurements",
            ReceiptBody(s, unverified.Id));
        Assert.Equal(HttpStatusCode.Conflict, legacyReceipt.StatusCode);
        Assert.Equal("PREHARVEST_REVIEW_REQUIRED", await ErrorCodeAsync(legacyReceipt));

        var recordedSpray = await s.Purchaser.PostAsJsonAsync("/api/spray-declarations", new
        {
            deviceId = "preharvest-test", clientOperationId = Guid.NewGuid(),
            capturedAt = DateTimeOffset.UtcNow, payloadSchemaVersion = 2,
            payload = new { entityId = Guid.NewGuid(), plotSeasonId = s.PlotSeasonId,
                appliedOn = "2026-12-08", informationSource = "Test field notebook",
                treatedAreaHa = "1", items = new[] { new { productName = "Test product",
                    substanceId, appliedAmount = "1", appliedUnit = "L" } } }
        });
        Assert.Equal(HttpStatusCode.Created, recordedSpray.StatusCode);

        var useRule = await s.Customer.PostAsJsonAsync("/api/preharvest/use-rules", new
        {
            marketId, substanceId, productName = "Test product", productUnit = "L",
            maxAmountPerHa = 2m, minimumDaysBeforeHarvest = 1, decision = "ALLOWED",
            sourceReference = "Test reviewed label and market rule v1",
            effectiveFrom = "2026-01-01", effectiveTo = "2026-12-31"
        });
        Assert.Equal(HttpStatusCode.Created, useRule.StatusCode);

        var review = await s.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new
        {
            plotSeasonId = s.PlotSeasonId, marketId, harvestOn = "2026-12-10",
            harvestDateSource = "Farmer estimate recorded 2026-12-01",
            evidenceRef = "Test field notebook",
            reason = "Recorded application reviewed; conditional sampling only"
        });
        Assert.Equal(HttpStatusCode.Created, review.StatusCode);
        var reviewed = (await review.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!;
        Assert.Equal("ELIGIBLE_FOR_SAMPLING", reviewed.Status);
        Assert.False(reviewed.NoSpraysConfirmed);

        var earlyHarvest = await s.Purchaser.PostAsJsonAsync("/api/procurements",
            ReceiptBody(s, reviewed.Id, "2026-12-08"));
        Assert.Equal(HttpStatusCode.Conflict, earlyHarvest.StatusCode);
        Assert.Equal("PREHARVEST_REVIEW_REQUIRED", await ErrorCodeAsync(earlyHarvest));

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
        var listed = await s.Purchaser.GetFromJsonAsync<JsonElement>(
            $"/api/preharvest/reviews?plotSeasonId={s.PlotSeasonId}");
        var staleRow = listed.GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("id").GetGuid() == reviewed.Id);
        Assert.Equal("REVIEW_REQUIRED", staleRow.GetProperty("status").GetString());
        var incompleteReview = await s.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new
        {
            plotSeasonId = s.PlotSeasonId, marketId, harvestOn = "2026-12-10",
            harvestDateSource = "Farmer estimate recorded 2026-12-01",
            applicationHistoryComplete = true, useConditionsChecked = true,
            buyerRequirementsChecked = true, noSpraysConfirmed = false,
            disqualifyingConflict = false, evidenceRef = "Test field notebook",
            reason = "Substance identified but applied dose and treated area are missing"
        });
        Assert.Equal(HttpStatusCode.Created, incompleteReview.StatusCode);
        var incomplete = (await incompleteReview.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!;
        Assert.Equal("REVIEW_REQUIRED", incomplete.Status);
        Assert.False(incomplete.NoSpraysConfirmed);
        Assert.Equal(1, incomplete.IncompleteSprayItemCount);
        var prohibitedSubstance = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ActiveSubstances.Add(new ActiveSubstance { Id = prohibitedSubstance,
                Code = $"TEST-{Guid.NewGuid():N}", Name = "Prohibited test substance" });
            await db.SaveChangesAsync();
            db.PreharvestUseRules.Add(new PreharvestUseRule { Id = Guid.NewGuid(), CompanyId = s.OwnerId,
                MarketId = marketId, SubstanceId = prohibitedSubstance, ProductName = "Blocked product",
                ProductUnit = "L", MaxAmountPerHa = 1m, MinimumDaysBeforeHarvest = 1,
                Decision = "PROHIBITED", SourceReference = "Test buyer prohibition v1",
                EffectiveFrom = new DateOnly(2026, 1, 1), EffectiveTo = new DateOnly(2026, 12, 31),
                ReviewedBy = s.Accounts["customer"].User.Id, ReviewedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var blockedSpray = await s.Purchaser.PostAsJsonAsync("/api/spray-declarations", new
        {
            deviceId = "preharvest-test", clientOperationId = Guid.NewGuid(),
            capturedAt = DateTimeOffset.UtcNow, payloadSchemaVersion = 2,
            payload = new { entityId = Guid.NewGuid(), plotSeasonId = s.PlotSeasonId,
                appliedOn = "2026-12-09", informationSource = "Test notebook",
                treatedAreaHa = "1", items = new[] { new { productName = "Blocked product",
                    substanceId = prohibitedSubstance, appliedAmount = "0.5", appliedUnit = "L" } } }
        });
        Assert.Equal(HttpStatusCode.Created, blockedSpray.StatusCode);
        var blockedReview = await s.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new
        {
            plotSeasonId = s.PlotSeasonId, marketId, harvestOn = "2026-12-10",
            harvestDateSource = "Farmer estimate recorded 2026-12-01",
            evidenceRef = "Test notebook", reason = "System evaluates reviewed prohibition"
        });
        Assert.Equal(HttpStatusCode.Created, blockedReview.StatusCode);
        var blocked = (await blockedReview.Content.ReadFromJsonAsync<PreharvestReviewResponse>(JsonOptions))!;
        Assert.Equal("INELIGIBLE", blocked.Status);
        Assert.Contains(blocked.Findings, x => x.Contains("prohibits"));
        using var checkScope = factory.Services.CreateScope();
        var checkDb = checkScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await checkDb.Procurements.CountAsync(x => x.CompanyId == s.OwnerId));
    }

    private static object ReceiptBody(LedgerScenario s, Guid reviewId, string harvestedOn = "2026-12-10") => LedgerScenario.CaptureCommand(new
    {
        entityId = Guid.NewGuid(), farmerId = s.FarmerId, collectionSiteId = s.FacilityId,
        receivingLocationId = s.LocationId, commodityId = s.CatalogCommodityId,
        receivedAt = DateTimeOffset.UtcNow,
        items = new[] { new { itemId = Guid.NewGuid(), lineNo = 1,
            plotSeasonId = s.PlotSeasonId, measuredValue = "20", measuredUnit = "KG",
            moisturePercent = "22.5", lotId = Guid.NewGuid(), sourceLotId = Guid.NewGuid(),
            preharvestReviewId = reviewId, harvestedOn } }
    }, 2);

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.TryGetProperty("code", out var code) ? code.GetString() : null;
    }
}
