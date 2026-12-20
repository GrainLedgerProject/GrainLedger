using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GrainLedger.Api.Data;
using GrainLedger.Api.Features.Catalogs;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GrainLedger.Api.IntegrationTests;

public sealed class PesticideProductTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Customer_manages_demo_product_with_two_ingredients_and_tenant_scoped_reads()
    {
        using var scenario = await LedgerScenario.CreateAsync(factory);
        var marketId = Guid.NewGuid(); var first = Guid.NewGuid(); var second = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Markets.Add(new Market { Id = marketId, Code = $"VN-{Guid.NewGuid():N}", Name = "Vietnam demo" });
            db.ActiveSubstances.AddRange(new ActiveSubstance { Id = first, Code = $"A-{Guid.NewGuid():N}", Name = "Substance A" },
                new ActiveSubstance { Id = second, Code = $"B-{Guid.NewGuid():N}", Name = "Substance B" });
            await db.SaveChangesAsync();
        }
        var payload = new { marketId, name = "Synthetic Mix 200SC", category = "Insecticide",
            sourceReference = "DEMO workbook", ingredients = new[] {
                new { substanceId = first, concentration = 120m, concentrationUnit = "G/L" },
                new { substanceId = second, concentration = 80m, concentrationUnit = "G/L" } },
            uses = new[] { new { targetPest = "Rice leaf folder", maxAmountPerHa = 0.4m,
                productUnit = "L", phiDays = 7, phiSimulated = true } } };
        var denied = await scenario.Purchaser.PostAsJsonAsync("/api/pesticide-products", payload);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var created = await scenario.Customer.PostAsJsonAsync("/api/pesticide-products", payload);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = createdBody.GetProperty("id").GetGuid();
        var listing = await scenario.Purchaser.GetFromJsonAsync<JsonElement>($"/api/pesticide-products?marketId={marketId}");
        var item = Assert.Single(listing.GetProperty("items").EnumerateArray());
        Assert.Equal(2, item.GetProperty("ingredients").GetArrayLength());
        Assert.Equal("DEMO_REFERENCE", item.GetProperty("status").GetString());
        var foreign = await scenario.ForeignCustomer.GetFromJsonAsync<JsonElement>($"/api/pesticide-products?marketId={marketId}");
        Assert.Empty(foreign.GetProperty("items").EnumerateArray());
        var update = await scenario.Customer.PutAsJsonAsync($"/api/pesticide-products/{id}", new {
            payload.marketId, payload.name, payload.category, payload.sourceReference, payload.ingredients,
            payload.uses, isArchived = true, expectedVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var stale = await scenario.Customer.PutAsJsonAsync($"/api/pesticide-products/{id}", new {
            payload.marketId, payload.name, payload.category, payload.sourceReference, payload.ingredients,
            payload.uses, isArchived = false, expectedVersion = 1 });
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        var after = await scenario.Purchaser.GetFromJsonAsync<JsonElement>($"/api/pesticide-products?marketId={marketId}");
        Assert.Empty(after.GetProperty("items").EnumerateArray());
    }
}
