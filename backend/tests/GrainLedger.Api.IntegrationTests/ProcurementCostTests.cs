using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using System.Text.Json;
using GrainLedger.Api.Data;
using GrainLedger.Api.Features.Capture;
using GrainLedger.Api.Features.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static GrainLedger.Api.IntegrationTests.LedgerScenario;

namespace GrainLedger.Api.IntegrationTests;

public sealed class ProcurementCostTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private static DateOnly Today => DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(7)).Date);
    private static CreateProcurementCostRequest Cost(Guid id, Guid? item, string category, string? price = null, string? amount = null,
        string? description = null) => new("cost-tests", Guid.NewGuid(), DateTimeOffset.UtcNow, 1,
            new(id, category, item, "VND", price, amount, Today, description));

    [Fact]
    public async Task Farmer_season_report_allocates_receipt_expenses_and_preserves_PRC_value_after_arrival()
    {
        using var s = await CreateAsync(factory);
        var workPath = $"/api/capture/work-items?seasonId={s.SeasonId}&from={Today.AddDays(-1):yyyy-MM-dd}&to={Today.AddDays(1):yyyy-MM-dd}";
        var beforeReceipt = await s.Purchaser.GetFromJsonAsync<JsonElement>(workPath);
        Assert.Equal(0, beforeReceipt.GetProperty("totalCount").GetInt32()); // No Farmer harvest date is not a Purchasing action.
        var receipt = await s.ReceiptAsync("100", "50");
        var procurement = receipt.GetProperty("id").GetGuid();
        var firstItem = receipt.GetProperty("items")[0].GetProperty("id").GetGuid();
        var secondItem = receipt.GetProperty("items")[1].GetProperty("id").GetGuid();
        var work = await s.Purchaser.GetFromJsonAsync<JsonElement>(workPath);
        Assert.Contains(work.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("kind").GetString() == "PURCHASE_PRICE_MISSING" &&
            x.GetProperty("procurementId").GetGuid() == procurement);
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Operator.GetAsync(workPath)).StatusCode);
        var path = $"/api/procurements/{procurement}/costs";
        Assert.Equal(HttpStatusCode.Created, (await s.Purchaser.PostAsJsonAsync(path,
            Cost(Guid.NewGuid(), firstItem, "PURCHASE", "100"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await s.Purchaser.PostAsJsonAsync(path,
            Cost(Guid.NewGuid(), secondItem, "PURCHASE", "100"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await s.Purchaser.PostAsJsonAsync(path,
            Cost(Guid.NewGuid(), null, "TRANSPORT", amount: "301"))).StatusCode);
        var afterPricing = await s.Purchaser.GetFromJsonAsync<JsonElement>(workPath);
        Assert.DoesNotContain(afterPricing.GetProperty("items").EnumerateArray(), x =>
            x.GetProperty("kind").GetString() == "PURCHASE_PRICE_MISSING" &&
            x.GetProperty("procurementId").GetGuid() == procurement);

        var reportPath = $"/api/procurement-costs/report?farmerId={s.FarmerId}&seasonId={s.SeasonId}";
        var report = (await s.Purchaser.GetFromJsonAsync<ProcurementCostReportResponse>(reportPath))!;
        Assert.Equal("150", report.RegisteredMassKg);
        Assert.Equal("15000", report.PurchaseVnd);
        Assert.Equal("301", report.TransportVnd);
        Assert.Equal("15301", report.RecordedTotalVnd);
        Assert.Equal("COMPLETE", report.Completeness);
        Assert.Equal(2, report.PricedLineCount);
        Assert.Single(report.Items);
        Assert.Equal(procurement, report.Items[0].ProcurementId);
        Assert.Equal("15301", report.Items[0].RecordedTotalVnd);
        Assert.Equal(HttpStatusCode.NotFound, (await s.ForeignCustomer.GetAsync(reportPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Operator.GetAsync(reportPath)).StatusCode);
        var dated = await s.Purchaser.GetFromJsonAsync<ProcurementCostReportResponse>(
            reportPath + $"&from={Today:yyyy-MM-dd}&to={Today:yyyy-MM-dd}");
        Assert.Equal("15301", dated!.RecordedTotalVnd);
        var outside = await s.Purchaser.GetFromJsonAsync<ProcurementCostReportResponse>(
            reportPath + $"&from={Today.AddDays(2):yyyy-MM-dd}&to={Today.AddDays(2):yyyy-MM-dd}");
        Assert.Equal(0, outside!.TotalCount);
        var csv = await s.Purchaser.GetAsync(reportPath.Replace("/report?", "/report.csv?") +
            $"&from={Today:yyyy-MM-dd}&to={Today:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
        var csvText = await csv.Content.ReadAsStringAsync();
        Assert.Contains("procurementCode,receivedAt", csvText);
        Assert.Contains("\"15301\"", csvText);
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Operator.GetAsync(
            reportPath.Replace("/report?", "/report.csv?"))).StatusCode);

        var detail = await GetAsync(s.Purchaser, $"/api/procurements/{procurement}");
        var accepted = detail.GetProperty("acceptedMassLines").EnumerateArray().ToArray();
        Assert.Equal(2, accepted.Length);
        Assert.Equal(100m, decimal.Parse(accepted[0].GetProperty("acceptedKg").GetString()!, CultureInfo.InvariantCulture));
        Assert.Equal(50m, decimal.Parse(accepted[1].GetProperty("acceptedKg").GetString()!, CultureInfo.InvariantCulture));
        Assert.Equal("150", detail.GetProperty("totalNetMassKg").GetString());
    }

    [Fact]
    public async Task Costs_create_replay_revise_void_and_history_leave_physical_stock_unchanged()
    {
        using var s = await CreateAsync(factory);
        var receipt = await s.ReceiptAsync("1000", "500");
        var procurement = receipt.GetProperty("id").GetGuid();
        var firstItem = receipt.GetProperty("items")[0].GetProperty("id").GetGuid();
        var lot = receipt.GetProperty("items")[0].GetProperty("lotId").GetGuid();
        var before = await s.LotAsync(lot, s.Customer);
        var path = $"/api/procurements/{procurement}/costs";
        var empty = (await s.Purchaser.GetFromJsonAsync<ProcurementCostsResponse>(path))!;
        Assert.Equal("NOT_RECORDED", empty.Completeness); Assert.Empty(empty.Items);
        var purchase = Cost(Guid.NewGuid(), firstItem, "PURCHASE", "7000.0005");
        using var created = await s.Purchaser.PostAsJsonAsync(path, purchase);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var cost = (await created.Content.ReadFromJsonAsync<ProcurementCostResponse>())!;
        Assert.Equal("7000001", cost.Amount); Assert.Equal("1000", cost.QuantityBasisKg);
        Assert.Equal(s.Accounts["purchaser"].User.Id, cost.RecordedBy);
        using var replay = await s.Purchaser.PostAsJsonAsync(path, purchase);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(cost.Id, (await replay.Content.ReadFromJsonAsync<ProcurementCostResponse>())!.Id);
        using var conflict = await s.Purchaser.PostAsJsonAsync(path, purchase with { Payload = purchase.Payload! with { UnitPricePerKg = "1" } });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Purchaser.PostAsJsonAsync(path, Cost(Guid.NewGuid(), firstItem, "PURCHASE", "7000"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await s.Purchaser.PostAsJsonAsync(path, Cost(Guid.NewGuid(), null, "TRANSPORT", amount: "500000"))).StatusCode);
        var summary = (await s.Customer.GetFromJsonAsync<ProcurementCostsResponse>(path + "?pageSize=1"))!;
        Assert.Single(summary.Items); Assert.True(summary.HasMore);
        Assert.Equal("7500001", summary.RecordedTotal); Assert.Equal("PARTIAL", summary.Completeness);
        Assert.Equal(1, summary.PurchaseLineCount); Assert.Equal(2, summary.TotalLineCount);

        var revise = new ReviseProcurementCostRequest("cost-tests", Guid.NewGuid(), DateTimeOffset.UtcNow, 1,
            new(1, "VND", "7100", null, Today, Reason: "Documented corrected purchase price"));
        using var updated = await s.Customer.PostAsJsonAsync($"{path}/{cost.Id}/revisions", revise);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal("7100000", (await updated.Content.ReadFromJsonAsync<ProcurementCostResponse>())!.Amount);
        using var stale = await s.Customer.PostAsJsonAsync($"{path}/{cost.Id}/revisions", revise with { ClientOperationId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        var voidRequest = new VoidProcurementCostRequest("cost-tests", Guid.NewGuid(), DateTimeOffset.UtcNow, 1, new(2, "Incorrect invoice; retain history"));
        Assert.Equal(HttpStatusCode.OK, (await s.Customer.PostAsJsonAsync($"{path}/{cost.Id}/void", voidRequest)).StatusCode);
        var history = (await s.Customer.GetFromJsonAsync<ProcurementCostHistoryResponse>($"{path}/{cost.Id}/history"))!;
        Assert.Equal(3, history.TotalCount);
        Assert.Equal(new[] { "VOID", "REVISE", "CREATE" }, history.Items.Select(x => x.Action));
        Assert.Equal("7000001", history.Items[2].Amount);
        summary = (await s.Customer.GetFromJsonAsync<ProcurementCostsResponse>(path))!;
        Assert.Equal("500000", summary.RecordedTotal); Assert.Equal("0", summary.PurchaseTotal);
        Assert.Equal("NOT_RECORDED", summary.Completeness);
        using var originalReplay = await s.Purchaser.PostAsJsonAsync(path, purchase);
        Assert.Equal(HttpStatusCode.OK, originalReplay.StatusCode);
        var original = (await originalReplay.Content.ReadFromJsonAsync<ProcurementCostResponse>())!;
        Assert.Equal(1, original.Version); Assert.Equal("7000001", original.Amount);
        Assert.Equal(3, (await s.Customer.GetFromJsonAsync<ProcurementCostHistoryResponse>($"{path}/{cost.Id}/history"))!.TotalCount);
        var after = await s.LotAsync(lot, s.Customer);
        Assert.Equal(Quantity(before), Quantity(after));
        Assert.Equal("RECEIVED_MATCHED", (await GetAsync(s.Purchaser, $"/api/procurements/{procurement}")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Cost_scope_denies_other_companies_staff_and_nonfinancial_roles()
    {
        using var s = await CreateAsync(factory);
        var receipt = await s.ReceiptAsync("10");
        var procurement = receipt.GetProperty("id").GetGuid();
        var path = $"/api/procurements/{procurement}/costs";
        var request = Cost(Guid.NewGuid(), null, "HANDLING", amount: "100000");
        Assert.Equal(HttpStatusCode.NotFound, (await s.ForeignCustomer.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await s.ForeignCustomer.PostAsJsonAsync(path, request)).StatusCode);
        foreach (var client in new[] { s.Admin, s.Manager, s.Operator })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path, request)).StatusCode);
        }
        var (user, session) = await factory.SeedUserAsync(Roles.PurchasingStaff, s.OwnerId);
        using var otherPurchaser = factory.CreateRealCookieClient(user, session);
        await CsrfAsync(otherPurchaser);
        Assert.Equal(HttpStatusCode.NotFound, (await otherPurchaser.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherPurchaser.PostAsJsonAsync(path, request)).StatusCode);
        using var created = await s.Purchaser.PostAsJsonAsync(path, request);
        var cost = (await created.Content.ReadFromJsonAsync<ProcurementCostResponse>())!;
        Assert.Equal(HttpStatusCode.NotFound, (await s.ForeignCustomer.GetAsync($"{path}/{cost.Id}/history")).StatusCode);
        // Authorization is re-read from persisted active role, not stale cookie claims.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var purchaser = await db.Users.SingleAsync(x => x.Id == s.Accounts["purchaser"].User.Id);
            purchaser.Role = Roles.ExportStaff; await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Purchaser.GetAsync(path)).StatusCode);
    }

    [Fact]
    public async Task Concurrent_purchase_creation_is_unique_and_cost_revisions_are_immutable()
    {
        using var s = await CreateAsync(factory);
        var receipt = await s.ReceiptAsync("10");
        var procurement = receipt.GetProperty("id").GetGuid();
        var item = receipt.GetProperty("items")[0].GetProperty("id").GetGuid();
        var path = $"/api/procurements/{procurement}/costs";
        var request = Cost(Guid.NewGuid(), item, "PURCHASE", "1");
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => s.Purchaser.PostAsJsonAsync(path, request)));
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.Created);
        Assert.Equal(3, results.Count(x => x.StatusCode == HttpStatusCode.OK));
        var cost = (await results[0].Content.ReadFromJsonAsync<ProcurementCostResponse>())!;
        var summary = (await s.Purchaser.GetFromJsonAsync<ProcurementCostsResponse>(path))!;
        Assert.Equal("COMPLETE", summary.Completeness); Assert.Equal("10", summary.RecordedTotal); Assert.Single(summary.Items);
        await using var owner = new NpgsqlConnection(factory.OwnerConnectionString); await owner.OpenAsync();
        await using var change = new NpgsqlCommand("UPDATE grainledger.capture_procurement_cost_revisions SET amount=11 WHERE cost_record_id=$1", owner);
        change.Parameters.AddWithValue(cost.Id);
        var error = await Assert.ThrowsAsync<PostgresException>(() => change.ExecuteNonQueryAsync());
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.OfflineOperations.CountAsync(x => x.ClientOperationId == request.ClientOperationId));
    }

    [Fact]
    public async Task Competing_purchase_requests_and_receipt_total_overflow_are_atomic()
    {
        using var s = await CreateAsync(factory);
        var receipt = await s.ReceiptAsync("1");
        var procurement = receipt.GetProperty("id").GetGuid();
        var item = receipt.GetProperty("items")[0].GetProperty("id").GetGuid();
        var path = $"/api/procurements/{procurement}/costs";
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            s.Purchaser.PostAsJsonAsync(path, Cost(Guid.NewGuid(), item, "PURCHASE", "1"))));
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.Created);
        Assert.Equal(2, results.Count(x => x.StatusCode == HttpStatusCode.Conflict));
        using var max = await s.Purchaser.PostAsJsonAsync(path, Cost(Guid.NewGuid(), null, "TRANSPORT", amount: "99999999999999999998"));
        Assert.Equal(HttpStatusCode.Created, max.StatusCode);
        using var over = await s.Purchaser.PostAsJsonAsync(path, Cost(Guid.NewGuid(), null, "HANDLING", amount: "1"));
        Assert.Equal(HttpStatusCode.BadRequest, over.StatusCode);
        var summary = (await s.Customer.GetFromJsonAsync<ProcurementCostsResponse>(path))!;
        Assert.Equal("99999999999999999999", summary.RecordedTotal);
        Assert.Equal(2, summary.TotalCount);
    }

    [Fact]
    public async Task Invalid_money_line_references_and_reasons_do_not_write_cost_records()
    {
        using var s = await CreateAsync(factory);
        var receipt = await s.ReceiptAsync("1.5");
        var otherReceipt = await s.ReceiptAsync("10");
        var procurement = receipt.GetProperty("id").GetGuid();
        var item = receipt.GetProperty("items")[0].GetProperty("id").GetGuid();
        var foreignItem = otherReceipt.GetProperty("items")[0].GetProperty("id").GetGuid();
        var path = $"/api/procurements/{procurement}/costs";
        var invalid = new[] {
            Cost(Guid.NewGuid(), item,"PURCHASE","0"),
            Cost(Guid.NewGuid(), item,"PURCHASE","1.1234567"),
            Cost(Guid.NewGuid(), item,"PURCHASE","1e2"),
            Cost(Guid.NewGuid(), foreignItem,"PURCHASE","1"),
            Cost(Guid.NewGuid(), null,"TRANSPORT",amount:"1.5"),
            Cost(Guid.NewGuid(), null,"HANDLING",amount:"-1"),
            Cost(Guid.NewGuid(), null,"OTHER",amount:"1"),
            Cost(Guid.NewGuid(), null,"HANDLING",amount:"1") with { Payload = new(Guid.NewGuid(), "HANDLING", null, "USD", null, "1", Today) },
            Cost(Guid.NewGuid(), null,"TRANSPORT",amount:"1") with { Payload = new(Guid.NewGuid(), "TRANSPORT", null, "VND", null, "1", Today.AddDays(1)) }
        };
        foreach (var request in invalid) Assert.Equal(HttpStatusCode.BadRequest, (await s.Purchaser.PostAsJsonAsync(path, request)).StatusCode);
        Assert.Empty((await s.Purchaser.GetFromJsonAsync<ProcurementCostsResponse>(path))!.Items);
        var valid = Cost(Guid.NewGuid(), item, "PURCHASE", "1");
        var cost = (await (await s.Purchaser.PostAsJsonAsync(path, valid)).Content.ReadFromJsonAsync<ProcurementCostResponse>())!;
        Assert.Equal("2", cost.Amount); // 1.5 VND rounds away from zero.
        var revise = new ReviseProcurementCostRequest("cost-tests", Guid.NewGuid(), DateTimeOffset.UtcNow, 1, new(1, "VND", "2", null, Today));
        Assert.Equal(HttpStatusCode.BadRequest, (await s.Customer.PostAsJsonAsync($"{path}/{cost.Id}/revisions", revise)).StatusCode);
        Assert.Equal(1, (await s.Customer.GetFromJsonAsync<ProcurementCostHistoryResponse>($"{path}/{cost.Id}/history"))!.TotalCount);
        var zero = revise with { ClientOperationId = Guid.NewGuid(), Payload = new(1, "VND", "0", null, Today,
            Description: "Documented no-charge procurement", Reason: "Correct source document") };
        Assert.Equal(HttpStatusCode.OK, (await s.Customer.PostAsJsonAsync($"{path}/{cost.Id}/revisions", zero)).StatusCode);
        var zeroSummary = (await s.Customer.GetFromJsonAsync<ProcurementCostsResponse>(path))!;
        Assert.Equal("0", zeroSummary.RecordedTotal); Assert.Equal("COMPLETE", zeroSummary.Completeness);
    }
}

public sealed class ProcurementCostMoneyTests
{
    [Fact]
    public void Shared_receipt_cost_uses_mass_and_deterministic_whole_VND_rounding()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        ProcurementCostEndpoints.MassShare[] shares = [new(first, 1, 100m), new(second, 2, 50m)];
        var allocated = ProcurementCostEndpoints.AllocateByMass(301m, shares);
        Assert.Equal(201m, allocated[first]);
        Assert.Equal(100m, allocated[second]);
        Assert.Equal(301m, allocated.Values.Sum());
        var tie = ProcurementCostEndpoints.AllocateByMass(1m,
            [new(first, 1, 1m), new(second, 2, 1m)]);
        Assert.Equal(1m, tie[first]);
        Assert.Equal(0m, tie[second]);
    }
    [Theory]
    [InlineData("0", true)] [InlineData("0.000001", true)] [InlineData("99999999999999.999999", true)]
    [InlineData("100000000000000", false)] [InlineData("1.0000001", false)] [InlineData("1e3", false)]
    [InlineData("-1", false)] [InlineData(" 1", false)]
    public void Price_precision_and_range_are_explicit(string input, bool valid) =>
        Assert.Equal(valid, ProcurementCostValues.TryPrice(input, out _));

    [Fact]
    public void Purchase_amount_handles_half_values_and_overflow_without_floating_point()
    {
        Assert.True(ProcurementCostValues.TryPurchaseAmount(1.5m, 1m, out var half)); Assert.Equal(2m, half);
        Assert.True(ProcurementCostValues.TryPurchaseAmount(1000m, 7000.0005m, out var amount)); Assert.Equal(7000001m, amount);
        Assert.True(ProcurementCostValues.TryPurchaseAmount(10000000000000.000001m, 499999.999999m, out var belowHalf));
        Assert.Equal(4999999999990000000m, belowHalf); // Exact fraction .499999999999 must not become .5 first.
        Assert.False(ProcurementCostValues.TryPurchaseAmount(99999999999999.999999m, 99999999999999.999999m, out _));
    }
}
