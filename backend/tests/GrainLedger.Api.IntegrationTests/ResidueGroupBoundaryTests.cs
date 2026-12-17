using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static GrainLedger.Api.IntegrationTests.LedgerScenario;
using static GrainLedger.Api.IntegrationTests.ResidueScenario;

namespace GrainLedger.Api.IntegrationTests;

public sealed class ResidueGroupBoundaryTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Group_stamps_each_receipt_policy_and_rejects_missing_member_adoption_atomically()
    {
        using var s = await CreateAsync(factory);
        var f = await ResidueScenario.CreateAsync(s);
        var now = DateTimeOffset.UtcNow;
        var missing = await ReceiptAtAsync(s, now.AddHours(-6));
        var first = await ReceiptAtAsync(s, now.AddHours(-4));
        var second = await ReceiptAtAsync(s, now.AddHours(-2));
        var boundary = now.AddHours(-3);

        var profile = f.RuleBody();
        profile["effectiveTo"] = JsonValue.Create(boundary);
        var firstPack = await f.PublishRuleAsync(profile, adopt: false);
        var firstFactor = f.FactorId!.Value;
        var code = profile["code"]!.GetValue<string>();
        var firstAdoption = await f.AdoptPackAsync(code, firstPack, now.AddHours(-5), boundary);

        var revised = (JsonObject)profile.DeepClone();
        revised["id"] = Guid.NewGuid();
        revised["versionNo"] = 2;
        revised["supersedesId"] = firstPack;
        revised["effectiveFrom"] = JsonValue.Create(boundary);
        revised["effectiveTo"] = null;
        var secondPack = await f.PublishRuleAsync(revised, adopt: false);
        var secondFactor = f.FactorId!.Value;
        var secondAdoption = await f.AdoptPackAsync(code, secondPack, boundary);

        var firstSource = Source(first);
        var secondSource = Source(second);
        var group = f.GroupBody([firstSource, secondSource], []);
        var published = await SendAsync(s.Customer, HttpMethod.Post, "/api/residue-source-groups", group);
        Assert.Equal(code, published.GetProperty("packCode").GetString());
        Assert.Equal($"PACK:{code}:{f.SubstanceId}", published.GetProperty("profileCode").GetString());
        var bindings = published.GetProperty("packBindings").EnumerateArray().ToArray();
        Assert.Equal(2, bindings.Length);
        AssertBinding(bindings, firstSource, firstPack, firstAdoption, firstFactor);
        AssertBinding(bindings, secondSource, secondPack, secondAdoption, secondFactor);
        var stored = await GetAsync(s.Customer, $"/api/residue-source-groups/{group["id"]!.GetValue<Guid>()}");
        var storedBindings = stored.GetProperty("packBindings").EnumerateArray().ToArray();
        Assert.Equal(2, storedBindings.Length);
        AssertBinding(storedBindings, firstSource, firstPack, firstAdoption, firstFactor);
        AssertBinding(storedBindings, secondSource, secondPack, secondAdoption, secondFactor);

        await AssertEvaluationAsync(f, first, firstSource, firstPack, firstAdoption, code);
        await AssertEvaluationAsync(f, second, secondSource, secondPack, secondAdoption, code);

        var rejected = f.GroupBody([firstSource, Source(missing)], []);
        var before = await GetAsync(s.Customer, "/api/residue-source-groups");
        await RejectedAsync(s.Customer, HttpMethod.Post, "/api/residue-source-groups", rejected, HttpStatusCode.BadRequest);
        var after = await GetAsync(s.Customer, "/api/residue-source-groups");
        Assert.Equal(before.GetProperty("items").GetRawText(), after.GetProperty("items").GetRawText());
        using var notFound = await s.Customer.GetAsync($"/api/residue-source-groups/{rejected["id"]!.GetValue<Guid>()}");
        Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        Unresolved(ResultOf(await f.EvaluateAsync(Lots(missing).Single()), f.SubstanceId));
    }

    private static async Task<JsonElement> ReceiptAtAsync(LedgerScenario s, DateTimeOffset receivedAt)
    {
        var body = JsonSerializer.SerializeToNode(s.ReceiptBody(Guid.NewGuid(), ["10"]))!.AsObject();
        body["payload"]!["receivedAt"] = JsonValue.Create(receivedAt);
        var receipt = await SendAsync(s.Purchaser, HttpMethod.Post, "/api/procurements", body);
        await s.ConfirmArrivalAsync(receipt);
        return receipt;
    }

    private static Guid Source(JsonElement receipt) => receipt.GetProperty("items")[0].GetProperty("sourceLotId").GetGuid();

    private static void AssertBinding(JsonElement[] bindings, Guid source, Guid pack, Guid adoption, Guid factor)
    {
        var binding = Assert.Single(bindings, x => x.GetProperty("sourceId").GetGuid() == source);
        Assert.Equal(pack, binding.GetProperty("packVersionId").GetGuid());
        Assert.Equal(adoption, binding.GetProperty("packAdoptionId").GetGuid());
        Assert.Equal(factor, binding.GetProperty("factorVersionId").GetGuid());
    }

    private static async Task AssertEvaluationAsync(ResidueScenario f, JsonElement receipt, Guid source, Guid pack, Guid adoption, string code)
    {
        var result = ResultOf(await f.EvaluateAsync(Lots(receipt).Single()), f.SubstanceId);
        Complete(result, 0.3m, 0.8m);
        Assert.Contains(result.GetProperty("provenance").EnumerateArray(), x =>
            x.GetProperty("sourceId").GetGuid() == source && x.GetProperty("kind").GetString() == "SOURCE_GROUP");
        Assert.Contains(result.GetProperty("rules").EnumerateArray(), x =>
            x.GetProperty("id").GetGuid() == pack && x.GetProperty("kind").GetString() == "PACK" &&
            x.GetProperty("policySettingId").GetGuid() == adoption && x.GetProperty("ruleCode").GetString() == code);
    }
}
