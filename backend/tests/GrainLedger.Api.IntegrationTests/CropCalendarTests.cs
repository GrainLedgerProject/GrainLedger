using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GrainLedger.Api.Data;
using GrainLedger.Api.Features.Capture;
using GrainLedger.Api.Features.Catalogs;
using GrainLedger.Api.Features.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GrainLedger.Api.IntegrationTests;

public sealed class CropCalendarTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Procurement_date_requires_a_two_sided_response_and_rejects_stale_revisions()
    {
        using var scenario = await LedgerScenario.CreateAsync(factory);
        var (farmer, session) = await factory.SeedUserAsync(Roles.Farmer, null);
        using var farmerClient = factory.CreateRealCookieClient(farmer, session);
        await LedgerScenario.CsrfAsync(farmerClient);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var seasonEnd = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(40));
            (await db.CropSeasons.SingleAsync(x => x.Id == scenario.SeasonId)).EndsOn = seasonEnd;
            var link = new FarmerAccessLink { Id = Guid.NewGuid(), CompanyId = scenario.OwnerId,
                FarmerId = scenario.FarmerId, UserId = farmer.Id,
                GrantedBy = scenario.Accounts["purchaser"].User.Id, GrantedAt = DateTimeOffset.UtcNow };
            db.Set<FarmerAccessLink>().Add(link);
            db.Set<FarmerPlotSeasonAssignment>().Add(new FarmerPlotSeasonAssignment { Id = Guid.NewGuid(),
                CompanyId = scenario.OwnerId, AccessLinkId = link.Id, PlotSeasonId = scenario.PlotSeasonId,
                StartsOn = new DateOnly(2026, 1, 1), EndsOn = seasonEnd,
                AssignedBy = scenario.Accounts["purchaser"].User.Id, AssignedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var path = $"/api/crop-calendar/plot-seasons/{scenario.PlotSeasonId}/procurement-schedule";
        Assert.Equal(HttpStatusCode.NotFound, (await scenario.ForeignCustomer.GetAsync(path)).StatusCode);
        var proposedDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(10)).ToString("yyyy-MM-dd");
        var counterDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(12)).ToString("yyyy-MM-dd");
        Assert.Equal(HttpStatusCode.BadRequest, (await scenario.Purchaser.PostAsJsonAsync(path,
            new { action = "PROPOSE", date = proposedDate, expectedRevision = 0 })).StatusCode);
        var harvest = await farmerClient.PostAsJsonAsync($"/api/crop-calendar/plot-seasons/{scenario.PlotSeasonId}/milestones",
            new { kind = "PLANNED_HARVEST", date = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5)).ToString("yyyy-MM-dd"), expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, harvest.StatusCode);
        var purchasingNotices = await scenario.Purchaser.GetFromJsonAsync<JsonElement>(
            "/api/capture/notifications?status=UNREAD");
        var harvestNotice = Assert.Single(purchasingNotices.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("plotSeasonId").GetGuid() == scenario.PlotSeasonId &&
            x.GetProperty("kind").GetString() == "PLANNED_HARVEST");
        Assert.Equal(HttpStatusCode.NotFound, (await farmerClient.PostAsync(
            $"/api/capture/notifications/{harvestNotice.GetProperty("id").GetGuid()}/read", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await scenario.Purchaser.PostAsync(
            $"/api/capture/notifications/{harvestNotice.GetProperty("id").GetGuid()}/read", null)).StatusCode);
        var readNotices = await scenario.Purchaser.GetFromJsonAsync<JsonElement>(
            "/api/capture/notifications?status=READ");
        Assert.Contains(readNotices.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("id").GetGuid() == harvestNotice.GetProperty("id").GetGuid());
        var updates = await scenario.Purchaser.GetFromJsonAsync<JsonElement>(
            $"/api/crop-calendar/harvest-updates?seasonId={scenario.SeasonId}");
        Assert.Contains(updates.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("plotSeasonId").GetGuid() == scenario.PlotSeasonId &&
            x.GetProperty("kind").GetString() == "PLANNED_HARVEST");
        Assert.Equal(HttpStatusCode.Forbidden, (await farmerClient.PostAsJsonAsync(path,
            new { action = "PROPOSE", date = proposedDate, expectedRevision = 0 })).StatusCode);
        var propose = await scenario.Purchaser.PostAsJsonAsync(path,
            new { action = "PROPOSE", date = proposedDate, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, propose.StatusCode);
        var farmerNotices = await farmerClient.GetFromJsonAsync<JsonElement>(
            "/api/capture/notifications?status=UNREAD");
        Assert.Contains(farmerNotices.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("plotSeasonId").GetGuid() == scenario.PlotSeasonId &&
            x.GetProperty("kind").GetString() == "PROCUREMENT_PROPOSED");
        var current = await farmerClient.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal("PROPOSED", current.GetProperty("status").GetString());
        Assert.True(current.GetProperty("canConfirm").GetBoolean());
        var tasks = await farmerClient.GetFromJsonAsync<JsonElement>("/api/crop-calendar/farmer/schedule-actions");
        Assert.Contains(tasks.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("plotSeasonId").GetGuid() == scenario.PlotSeasonId &&
            x.GetProperty("kind").GetString() == "CONFIRM_APPOINTMENT");
        var counter = await farmerClient.PostAsJsonAsync(path,
            new { action = "COUNTER", date = counterDate, expectedRevision = 1 });
        Assert.Equal(HttpStatusCode.OK, counter.StatusCode);
        purchasingNotices = await scenario.Purchaser.GetFromJsonAsync<JsonElement>(
            "/api/capture/notifications?status=UNREAD");
        Assert.Contains(purchasingNotices.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("kind").GetString() == "PROCUREMENT_COUNTERED");
        var purchasingTasks = await scenario.Purchaser.GetFromJsonAsync<JsonElement>(
            $"/api/capture/work-items?seasonId={scenario.SeasonId}");
        Assert.Contains(purchasingTasks.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("plotSeasonId").GetGuid() == scenario.PlotSeasonId &&
            x.GetProperty("kind").GetString() == "APPOINTMENT_COUNTERED");
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await scenario.Purchaser.PostAsJsonAsync(path,
            new { action = "CONFIRM", expectedRevision = 1 })).StatusCode);
        var confirm = await scenario.Purchaser.PostAsJsonAsync(path,
            new { action = "CONFIRM", expectedRevision = 2 });
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        farmerNotices = await farmerClient.GetFromJsonAsync<JsonElement>(
            "/api/capture/notifications?status=UNREAD");
        Assert.Contains(farmerNotices.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("kind").GetString() == "PROCUREMENT_CONFIRMED");
        var overview = await scenario.Purchaser.GetFromJsonAsync<JsonElement>(
            $"/api/crop-calendar/overview?bySeason=true&seasonId={scenario.SeasonId}");
        var plot = Assert.Single(overview.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("plotSeasonId").GetGuid() == scenario.PlotSeasonId);
        Assert.Equal("CONFIRMED", plot.GetProperty("scheduleStatus").GetString());
        Assert.Equal(counterDate, plot.GetProperty("plannedProcurementOn").GetString());
        var after = await farmerClient.GetFromJsonAsync<JsonElement>("/api/crop-calendar/farmer/schedule-actions");
        Assert.DoesNotContain(after.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("kind").GetString() == "CONFIRM_APPOINTMENT");
    }

    [Fact]
    public async Task Season_calendar_scopes_farmer_and_matches_detail_event_ids_across_months()
    {
        using var scenario = await LedgerScenario.CreateAsync(factory);
        var (farmer, session) = await factory.SeedUserAsync(Roles.Farmer, null);
        using var farmerClient = factory.CreateRealCookieClient(farmer, session);
        var otherPlotSeasonId = Guid.NewGuid();
        var marketId = Guid.NewGuid();
        var sprayId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var link = new FarmerAccessLink { Id = Guid.NewGuid(), CompanyId = scenario.OwnerId,
                FarmerId = scenario.FarmerId, UserId = farmer.Id, GrantedBy = scenario.Accounts["purchaser"].User.Id,
                GrantedAt = DateTimeOffset.UtcNow };
            db.Set<FarmerAccessLink>().Add(link);
            await db.SaveChangesAsync();
            db.Set<FarmerPlotSeasonAssignment>().Add(new FarmerPlotSeasonAssignment { Id = Guid.NewGuid(),
                CompanyId = scenario.OwnerId, AccessLinkId = link.Id, PlotSeasonId = scenario.PlotSeasonId,
                StartsOn = new DateOnly(2026, 1, 1), EndsOn = new DateOnly(2026, 12, 31),
                AssignedBy = scenario.Accounts["purchaser"].User.Id, AssignedAt = DateTimeOffset.UtcNow });
            var otherFarmerId = Guid.NewGuid(); var otherPlotId = Guid.NewGuid();
            db.Farmers.Add(new Farmer { Id = otherFarmerId, CompanyId = scenario.OwnerId,
                Code = $"F-{Guid.NewGuid():N}", Name = "Other farmer" });
            await db.SaveChangesAsync();
            db.Plots.Add(new Plot { Id = otherPlotId, CompanyId = scenario.OwnerId, FarmerId = otherFarmerId,
                Code = $"P-{Guid.NewGuid():N}", BoundaryGeojson = "{\"type\":\"Point\",\"coordinates\":[106,10]}", AreaHa = 1 });
            db.Markets.Add(new Market { Id = marketId, Code = $"CAL-{Guid.NewGuid():N}", Name = "Vietnam demo" });
            await db.SaveChangesAsync();
            db.PlotSeasons.Add(new PlotSeason { Id = otherPlotSeasonId, CompanyId = scenario.OwnerId,
                PlotId = otherPlotId, SeasonId = scenario.SeasonId, RiceVariety = "ST25" });
            (await db.PlotSeasons.SingleAsync(x => x.Id == scenario.PlotSeasonId)).TargetMarketId = marketId;
            var productId = Guid.NewGuid();
            db.PesticideProducts.Add(new PesticideProduct { Id = productId, CompanyId = scenario.OwnerId,
                MarketId = marketId, Name = "Demo product", Category = "INSECTICIDE", SourceReference = "SIMULATED",
                RecordedBy = scenario.Accounts["purchaser"].User.Id, RecordedAt = DateTimeOffset.UtcNow });
            db.PesticideProductUses.Add(new PesticideProductUse { Id = Guid.NewGuid(), CompanyId = scenario.OwnerId,
                ProductId = productId, TargetPest = "Demo", MaxAmountPerHa = 1, ProductUnit = "L", PhiDays = 14 });
            db.SprayDeclarations.Add(new SprayDeclaration { Id = sprayId, CompanyId = scenario.OwnerId,
                PlotSeasonId = scenario.PlotSeasonId, AppliedOn = new DateOnly(2026, 11, 25),
                RecordedBy = scenario.Accounts["purchaser"].User.Id, RecordedAt = DateTimeOffset.UtcNow });
            db.SprayItems.Add(new SprayItem { Id = itemId, CompanyId = scenario.OwnerId,
                DeclarationId = sprayId, ProductName = "Demo product", AppliedAmount = 0.5m, AppliedUnit = "L" });
            await db.SaveChangesAsync();
        }
        var seasons = await farmerClient.GetFromJsonAsync<JsonElement>("/api/crop-calendar/farmer/seasons");
        Assert.Contains(seasons.GetProperty("items").EnumerateArray(), x => x.GetProperty("id").GetGuid() == scenario.SeasonId);
        var monthPath = $"/api/crop-calendar/seasons/{scenario.SeasonId}/month?monthStart=2026-12-01";
        var farmerMonth = await farmerClient.GetFromJsonAsync<JsonElement>(monthPath);
        Assert.Single(farmerMonth.GetProperty("plots").EnumerateArray());
        Assert.True(farmerMonth.GetProperty("canRecordCropDates").GetBoolean());
        Assert.False(farmerMonth.GetProperty("canPlanProcurement").GetBoolean());
        var phi = Assert.Single(farmerMonth.GetProperty("events").EnumerateArray());
        Assert.Equal("PHI_END", phi.GetProperty("kind").GetString());
        Assert.Equal(itemId, phi.GetProperty("sourceId").GetGuid());
        Assert.Equal("2026-12-09", phi.GetProperty("date").GetString());
        var detail = await farmerClient.GetFromJsonAsync<JsonElement>($"/api/crop-calendar/plot-seasons/{scenario.PlotSeasonId}");
        Assert.Contains(detail.GetProperty("events").EnumerateArray(), x =>
            x.GetProperty("kind").GetString() == "PHI_END" && x.GetProperty("sourceId").GetGuid() == itemId);
        var staffMonth = await scenario.Purchaser.GetFromJsonAsync<JsonElement>(monthPath);
        Assert.Equal(2, staffMonth.GetProperty("plots").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await farmerClient.GetAsync($"/api/crop-calendar/plot-seasons/{otherPlotSeasonId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await scenario.ForeignCustomer.GetAsync(monthPath)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await scenario.Purchaser.GetAsync($"/api/crop-calendar/seasons/{scenario.SeasonId}/month?monthStart=2026-12-02")).StatusCode);
        var whole = await farmerClient.GetFromJsonAsync<JsonElement>(monthPath + "&wholeSeason=true");
        Assert.Contains(whole.GetProperty("events").EnumerateArray(), x => x.GetProperty("kind").GetString() == "SPRAY");
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var assignment = await db.Set<FarmerPlotSeasonAssignment>()
                .SingleAsync(x => x.PlotSeasonId == scenario.PlotSeasonId && x.CompanyId == scenario.OwnerId);
            assignment.Status = "REVOKED";
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.NotFound, (await farmerClient.GetAsync(monthPath)).StatusCode);
        var afterRevoke = await farmerClient.GetFromJsonAsync<JsonElement>("/api/crop-calendar/farmer/seasons");
        Assert.Empty(afterRevoke.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Purchasing_can_revise_crop_dates_and_calendar_uses_only_latest_revision()
    {
        using var scenario = await LedgerScenario.CreateAsync(factory);
        var path = $"/api/crop-calendar/plot-seasons/{scenario.PlotSeasonId}";
        var first = await scenario.Purchaser.PostAsJsonAsync(path + "/milestones", new {
            kind = "PLANNED_HARVEST", date = "2026-10-20", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var stale = await scenario.Purchaser.PostAsJsonAsync(path + "/milestones", new {
            kind = "PLANNED_HARVEST", date = "2026-11-20", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        var revised = await scenario.Purchaser.PostAsJsonAsync(path + "/milestones", new {
            kind = "PLANNED_HARVEST", date = "2026-11-20", expectedRevision = 1, evidenceRef = "Updated estimate" });
        Assert.Equal(HttpStatusCode.OK, revised.StatusCode);
        var revision = (await revised.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetInt32();
        Assert.Equal(2, revision);
        var oct = await scenario.Purchaser.GetFromJsonAsync<JsonElement>($"/api/crop-calendar/seasons/{scenario.SeasonId}/month?monthStart=2026-10-01");
        Assert.DoesNotContain(oct.GetProperty("events").EnumerateArray(), x => x.GetProperty("kind").GetString() == "PLANNED_HARVEST");
        var nov = await scenario.Purchaser.GetFromJsonAsync<JsonElement>($"/api/crop-calendar/seasons/{scenario.SeasonId}/month?monthStart=2026-11-01");
        Assert.Single(nov.GetProperty("events").EnumerateArray(), x => x.GetProperty("kind").GetString() == "PLANNED_HARVEST");
        var managerPost = await scenario.Customer.PostAsJsonAsync(path + "/milestones", new {
            kind = "SOWN", date = "2026-08-01", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.Forbidden, managerPost.StatusCode);
        var overview = await scenario.Purchaser.GetFromJsonAsync<JsonElement>($"/api/crop-calendar/overview?bySeason=true&seasonId={scenario.SeasonId}");
        Assert.Contains(overview.GetProperty("items").EnumerateArray(), x => x.GetProperty("seasonId").GetGuid() == scenario.SeasonId);
    }

    [Fact]
    public async Task Calendar_shows_recorded_product_amount_area_and_demo_phi()
    {
        using var scenario = await LedgerScenario.CreateAsync(factory);
        var marketId = Guid.NewGuid(); var substanceId = Guid.NewGuid();
        var productId = Guid.NewGuid(); var sprayId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Markets.Add(new Market { Id = marketId, Code = $"CAL-{Guid.NewGuid():N}", Name = "Vietnam demo" });
            db.ActiveSubstances.Add(new ActiveSubstance { Id = substanceId, Code = $"CAL-{Guid.NewGuid():N}", Name = "Fenobucarb" });
            (await db.PlotSeasons.SingleAsync(x => x.Id == scenario.PlotSeasonId)).TargetMarketId = marketId;
            await db.SaveChangesAsync();
            db.PesticideProducts.Add(new PesticideProduct { Id = productId, CompanyId = scenario.OwnerId,
                MarketId = marketId, Name = "Abasa 755EC", Category = "INSECTICIDE", SourceReference = "SIMULATED label",
                RecordedBy = scenario.Accounts["purchaser"].User.Id, RecordedAt = DateTimeOffset.UtcNow });
            db.PesticideProductUses.Add(new PesticideProductUse { Id = Guid.NewGuid(), CompanyId = scenario.OwnerId,
                ProductId = productId, TargetPest = "Demo pest", MaxAmountPerHa = 1m, ProductUnit = "L",
                PhiDays = 14, PhiSimulated = true });
            db.SprayDeclarations.Add(new SprayDeclaration { Id = sprayId, CompanyId = scenario.OwnerId,
                PlotSeasonId = scenario.PlotSeasonId, AppliedOn = new DateOnly(2026, 12, 10),
                TreatedAreaHa = 1m, RecordedBy = scenario.Accounts["purchaser"].User.Id,
                RecordedAt = DateTimeOffset.UtcNow });
            db.SprayItems.Add(new SprayItem { Id = Guid.NewGuid(), CompanyId = scenario.OwnerId,
                DeclarationId = sprayId, ProductName = "Abasa 755EC", SubstanceId = substanceId,
                AppliedAmount = 0.5m, AppliedUnit = "L" });
            db.CropMilestones.Add(new CropMilestone { Id = Guid.NewGuid(), CompanyId = scenario.OwnerId,
                PlotSeasonId = scenario.PlotSeasonId, Kind = "PLANNED_HARVEST", Revision = 1,
                Date = new DateOnly(2026, 12, 15), RecordedBy = scenario.Accounts["purchaser"].User.Id,
                RecordedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var calendar = await scenario.Purchaser.GetFromJsonAsync<JsonElement>($"/api/crop-calendar/plot-seasons/{scenario.PlotSeasonId}");
        var spray = Assert.Single(calendar.GetProperty("events").EnumerateArray(), x => x.GetProperty("kind").GetString() == "SPRAY");
        Assert.Contains("Abasa 755EC · 0.5 L · PHI 14 ngày (demo)", spray.GetProperty("label").GetString());
        Assert.Equal(1m, spray.GetProperty("treatedAreaHa").GetDecimal());
        var product = Assert.Single(spray.GetProperty("sprayProducts").EnumerateArray());
        Assert.Equal(0.5m, product.GetProperty("appliedAmount").GetDecimal());
        Assert.Equal(14, product.GetProperty("phiDays").GetInt32());
        Assert.True(product.GetProperty("phiSimulated").GetBoolean());
        Assert.Equal("2026-12-24", product.GetProperty("earliestHarvestOn").GetString());
        Assert.Equal("Fenobucarb", Assert.Single(product.GetProperty("activeSubstances").EnumerateArray()).GetString());
        Assert.Contains(calendar.GetProperty("events").EnumerateArray(), x => x.GetProperty("kind").GetString() == "PHI_END" &&
            x.GetProperty("date").GetString() == "2026-12-24");
        Assert.Contains(calendar.GetProperty("warnings").EnumerateArray(), x =>
            x.GetString()!.Contains("15/12/2026") && x.GetString()!.Contains("24/12/2026"));
    }

    [Fact]
    public async Task Farmer_reports_crop_dates_and_purchasing_plans_procurement_for_the_same_plot_season()
    {
        using var scenario = await LedgerScenario.CreateAsync(factory);
        var (farmer, session) = await factory.SeedUserAsync(Roles.Farmer, null);
        using var farmerClient = factory.CreateRealCookieClient(farmer, session);
        await LedgerScenario.CsrfAsync(farmerClient);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var link = new FarmerAccessLink { Id = Guid.NewGuid(), CompanyId = scenario.OwnerId,
                FarmerId = scenario.FarmerId, UserId = farmer.Id, GrantedBy = scenario.Accounts["purchaser"].User.Id,
                GrantedAt = DateTimeOffset.UtcNow };
            db.Set<FarmerAccessLink>().Add(link);
            db.Set<FarmerPlotSeasonAssignment>().Add(new FarmerPlotSeasonAssignment { Id = Guid.NewGuid(),
                CompanyId = scenario.OwnerId, AccessLinkId = link.Id, PlotSeasonId = scenario.PlotSeasonId,
                StartsOn = new DateOnly(2026, 1, 1), EndsOn = new DateOnly(2026, 12, 31),
                AssignedBy = scenario.Accounts["purchaser"].User.Id, AssignedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var path = $"/api/crop-calendar/plot-seasons/{scenario.PlotSeasonId}";
        var initial = await farmerClient.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        var sowing = await farmerClient.PostAsJsonAsync($"{path}/milestones", new {
            kind = "SOWN", date = "2026-08-01", expectedRevision = 0, evidenceRef = "Farmer notebook" });
        Assert.Equal(HttpStatusCode.OK, sowing.StatusCode);
        var planned = await farmerClient.PostAsJsonAsync($"{path}/milestones", new {
            kind = "PLANNED_HARVEST", date = "2026-12-20", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, planned.StatusCode);
        var existingReceipt = await scenario.Purchaser.PostAsJsonAsync("/api/procurements",
            scenario.ReceiptBody(Guid.NewGuid(), ["20"]));
        Assert.True(existingReceipt.StatusCode == HttpStatusCode.Created, await existingReceipt.Content.ReadAsStringAsync());
        var actual = await farmerClient.PostAsJsonAsync($"{path}/milestones", new {
            kind = "HARVEST_REPORTED", date = "2026-12-17", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, actual.StatusCode);
        var marketId = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Markets.Add(new Market { Id = marketId, Code = $"CAL-{Guid.NewGuid():N}", Name = "Calendar test market" });
            await db.SaveChangesAsync();
        }
        var wrongReview = await scenario.Purchaser.PostAsJsonAsync("/api/preharvest/reviews", new {
            plotSeasonId = scenario.PlotSeasonId, marketId, harvestOn = "2026-12-20",
            evidenceRef = "Field record", reason = "Calendar check", harvestDateSource = "Farmer estimate" });
        Assert.Equal(HttpStatusCode.Conflict, wrongReview.StatusCode);
        var wrongReceipt = await scenario.Purchaser.PostAsJsonAsync("/api/procurements",
            scenario.ReceiptBody(Guid.NewGuid(), ["20"]));
        Assert.Equal(HttpStatusCode.Conflict, wrongReceipt.StatusCode);
        var stale = await farmerClient.PostAsJsonAsync($"{path}/milestones", new {
            kind = "HARVEST_REPORTED", date = "2026-12-16", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        var forbidden = await farmerClient.PostAsJsonAsync($"{path}/milestones", new {
            kind = "PLANNED_PROCUREMENT", date = "2026-12-18", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var (otherFarmer, otherSession) = await factory.SeedUserAsync(Roles.Farmer, null);
        using var otherClient = factory.CreateRealCookieClient(otherFarmer, otherSession);
        Assert.Equal(HttpStatusCode.NotFound, (await otherClient.GetAsync(path)).StatusCode);
        var appointment = await scenario.Purchaser.PostAsJsonAsync($"{path}/milestones", new {
            kind = "PLANNED_PROCUREMENT", date = "2026-12-19", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, appointment.StatusCode);
        var matchingBody = JsonSerializer.SerializeToNode(scenario.ReceiptBody(Guid.NewGuid(), ["20"]))!;
        matchingBody["payload"]!["items"]![0]!["harvestedOn"] = "2026-12-17";
        var matchingReceipt = await scenario.Purchaser.PostAsJsonAsync("/api/procurements", matchingBody);
        Assert.True(matchingReceipt.StatusCode == HttpStatusCode.Created, await matchingReceipt.Content.ReadAsStringAsync());
        var calendar = await scenario.Purchaser.GetFromJsonAsync<System.Text.Json.JsonElement>(path);
        Assert.Equal("PURCHASED", calendar.GetProperty("status").GetString());
        Assert.Equal(4, calendar.GetProperty("milestones").GetArrayLength());
        Assert.Contains(calendar.GetProperty("events").EnumerateArray(), x => x.GetProperty("kind").GetString() == "PROCUREMENT");
        Assert.Contains(calendar.GetProperty("events").EnumerateArray(), x => x.GetProperty("kind").GetString() == "HARVEST_ON_PRC");
        var overview = await scenario.Purchaser.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/crop-calendar/overview?from=2026-12-01&to=2026-12-31");
        Assert.Contains(overview.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("plotSeasonId").GetGuid() == scenario.PlotSeasonId &&
            x.GetProperty("status").GetString() == "PURCHASED");
        var awaiting = await scenario.Purchaser.GetFromJsonAsync<JsonElement>(
            "/api/crop-calendar/overview?from=2026-12-01&to=2026-12-31&excludePurchased=true");
        Assert.DoesNotContain(awaiting.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("plotSeasonId").GetGuid() == scenario.PlotSeasonId);
        Assert.Equal(HttpStatusCode.Forbidden, (await farmerClient.GetAsync("/api/crop-calendar/overview")).StatusCode);
        using var check = factory.Services.CreateScope();
        var dbCheck = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(4, await dbCheck.CropMilestones.CountAsync(x => x.PlotSeasonId == scenario.PlotSeasonId));
    }
}
