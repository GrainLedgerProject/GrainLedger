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
        using var check = factory.Services.CreateScope();
        var dbCheck = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(4, await dbCheck.CropMilestones.CountAsync(x => x.PlotSeasonId == scenario.PlotSeasonId));
    }
}
