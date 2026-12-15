using System.Net;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using GrainLedger.Api.Features.Identity;
using Npgsql;
using Xunit;
using static GrainLedger.Api.IntegrationTests.LedgerScenario;

namespace GrainLedger.Api.IntegrationTests;

public sealed class CorrectionOutputLocationTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Forward_migration_cli_upgrades_an_existing_pending_correction_without_rewriting_stock()
    {
        var previous = new ApiFactory { MigrationTarget = "20261128000000_ExportRiceVarietyRequirement" };
        await previous.InitializeAsync();
        try
        {
            // Current Capture writes these later columns; remove the test shim before the forward migration.
            await using (var connection = new NpgsqlConnection(previous.OwnerConnectionString))
            {
                await connection.OpenAsync();
                await using var add = new NpgsqlCommand("ALTER TABLE grainledger.capture_plot_seasons ADD COLUMN target_market_id uuid, ADD COLUMN commitment_note text", connection);
                await add.ExecuteNonQueryAsync();
            }
            using var s = await CreateAsync(previous);
            var (source, original, correction, replacement) = await PrepareAsync(s);
            var route = $"/api/ledger/corrections/{correction}/reconcile";
            using var blocked = await RawAsync(s.Manager, HttpMethod.Post, route, Review(s, original, replacement));
            Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
            Assert.Contains("Replacement must retain reconciled current physical locations", await blocked.Content.ReadAsStringAsync());
            await using (var connection = new NpgsqlConnection(previous.OwnerConnectionString))
            {
                await connection.OpenAsync();
                await using var drop = new NpgsqlCommand("ALTER TABLE grainledger.capture_plot_seasons DROP COLUMN target_market_id, DROP COLUMN commitment_note", connection);
                await drop.ExecuteNonQueryAsync();
            }
            await MigrateCliAsync(previous);
            Assert.Equal(0m, Quantity(await s.LotAsync(source)));
            Assert.Equal(1400m, Quantity(await s.LotAsync(Output(original, 1))));
            await SendAsync(s.Manager, HttpMethod.Post, route, Review(s, original, replacement));
            await SendAsync(s.Operator, HttpMethod.Post, $"/api/ledger/corrections/{correction}/commit",
                new { replacementOperationId = replacement.GetProperty("id").GetGuid() });
            Assert.Equal(0m, Quantity(await s.LotAsync(source)));
            Assert.Equal(0m, Quantity(await s.LotAsync(Output(original, 1))));
            Assert.Equal(1400m, Quantity(await s.LotAsync(Output(replacement, 1))));
        }
        finally { await previous.DisposeAsync(); }
    }

    [Fact]
    public async Task Milling_location_correction_moves_only_the_intended_fraction_and_keeps_input_consumed()
    {
        using var s = await CreateAsync(factory);
        var (source, original, correction, replacement) = await PrepareAsync(s);
        var oldOutputs = original.GetProperty("outputs").EnumerateArray().ToArray();
        var oldCodes = oldOutputs.Select(o => o.GetProperty("code").GetString()).ToArray();
        var evidence = Review(s, original, replacement);
        var route = $"/api/ledger/corrections/{correction}/reconcile";
        await RejectedAsync(s.Operator, HttpMethod.Post, route, evidence, HttpStatusCode.Forbidden);
        var (unassigned, session) = await factory.SeedUserAsync(Roles.MillManager, s.Accounts["manager"].User.OrganizationId);
        using var outsider = factory.CreateRealCookieClient(unassigned, session);
        await CsrfAsync(outsider);
        await RejectedAsync(outsider, HttpMethod.Post, route, evidence, HttpStatusCode.Forbidden);
        await SendAsync(s.Manager, HttpMethod.Post, route, evidence);
        Assert.Equal(0m, Quantity(await s.LotAsync(source)));
        Assert.Equal(1400m, Quantity(await s.LotAsync(oldOutputs[1].GetProperty("id").GetGuid())));
        var body = new { replacementOperationId = replacement.GetProperty("id").GetGuid() };
        var commit = $"/api/ledger/corrections/{correction}/commit";
        await SendAsync(s.Operator, HttpMethod.Post, commit, body);
        await SendAsync(s.Operator, HttpMethod.Post, commit, body); // Stable retry must not post twice.
        Assert.Equal(0m, Quantity(await s.LotAsync(source)));
        decimal[] expected = [8400m, 1400m, 1120m, 2800m];
        for (var i = 0; i < oldOutputs.Length; i++)
        {
            Assert.Equal(0m, Quantity(await s.LotAsync(oldOutputs[i].GetProperty("id").GetGuid())));
            var lot = await s.LotAsync(Output(replacement, i));
            Assert.Equal(expected[i], Quantity(lot));
            Assert.Equal(oldCodes[i], lot.GetProperty("code").GetString());
            Assert.Contains(lot.GetProperty("positions").EnumerateArray(), p =>
                p.GetProperty("locationId").GetGuid() == (i == 1 ? s.SecondLocationId : s.LocationId) &&
                Decimal(p.GetProperty("quantityKg")) == expected[i]);
        }
        Assert.Equal(14000m, expected.Sum() + 280m);
        Assert.Equal("CORRECTED", (await GetAsync(s.Operator, $"/api/ledger/operations/{original.GetProperty("id").GetGuid()}")).GetProperty("status").GetString());
        await using var c = new NpgsqlConnection(factory.OwnerConnectionString);
        await c.OpenAsync();
        await using var q = new NpgsqlCommand("SELECT count(*) FROM grainledger.ledger_events WHERE operation_id=$1 AND kind='PROCESSING_COMPENSATION'", c);
        q.Parameters.AddWithValue(original.GetProperty("id").GetGuid());
        Assert.Equal(1L, (long)(await q.ExecuteScalarAsync())!);
        await using var projection = new NpgsqlCommand("SELECT count(*) FROM grainledger.ledger_positions p FULL JOIN (SELECT lot_id,location_id,sum(quantity_kg) kg FROM grainledger.ledger_postings GROUP BY lot_id,location_id) posted USING(lot_id,location_id) WHERE coalesce(p.quantity_kg,0)<>coalesce(posted.kg,0) OR coalesce(p.quantity_kg,0)<0", c);
        Assert.Equal(0L, (long)(await projection.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Moving_destination_does_not_allow_fabricating_current_positions_or_using_a_stale_review()
    {
        using var s = await CreateAsync(factory);
        var (source, original, correction, replacement) = await PrepareAsync(s);
        var request = Review(s, original, replacement);
        var wrongPosition = request.DeepClone().AsObject();
        wrongPosition["reconciliation"]![1]!["locationId"] = s.SecondLocationId.ToString();
        var route = $"/api/ledger/corrections/{correction}/reconcile";
        await RejectedAsync(s.Manager, HttpMethod.Post, route, wrongPosition);
        var stale = request.DeepClone().AsObject();
        stale["replacementVersion"] = Guid.NewGuid().ToString();
        await RejectedAsync(s.Manager, HttpMethod.Post, route, stale);
        await SendAsync(s.Manager, HttpMethod.Post, route, request);
        var edit = new JsonObject();
        foreach (var field in new[] { "id", "ownerId", "facilityId", "kind", "equipmentId", "occurredAt", "inputs", "outputs", "declaredLossKg" })
            edit[field] = JsonSerializer.SerializeToNode(replacement.GetProperty(field));
        edit["outputs"]![0]!["locationId"] = s.SecondLocationId.ToString();
        await s.UpdateDraftAsync(replacement.GetProperty("id").GetGuid(), edit);
        await RejectedAsync(s.Operator, HttpMethod.Post, $"/api/ledger/corrections/{correction}/commit",
            new { replacementOperationId = replacement.GetProperty("id").GetGuid() });
        Assert.Equal(0m, Quantity(await s.LotAsync(source)));
        Assert.Equal(1400m, Quantity(await s.LotAsync(Output(original, 1))));
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("deleted")]
    [InlineData("isolation")]
    public async Task Review_rechecks_destination_scope_and_active_storage_after_draft_creation(string change)
    {
        using var s = await CreateAsync(factory);
        var (source, original, correction, replacement) = await PrepareAsync(s);
        await using var c = new NpgsqlConnection(factory.OwnerConnectionString);
        await c.OpenAsync();
        // Isolated fixture configuration change after the draft: review must revalidate it.
        var sql = change switch
        {
            "foreign" => "UPDATE grainledger.ledger_locations SET facility_id=$2 WHERE id=$1",
            "deleted" => "UPDATE grainledger.ledger_locations SET is_deleted=true WHERE id=$1",
            _ => "UPDATE grainledger.ledger_locations SET kind='ISOLATION' WHERE id=$1"
        };
        await using var q = new NpgsqlCommand(sql, c);
        q.Parameters.AddWithValue(s.SecondLocationId);
        if (change == "foreign") q.Parameters.AddWithValue(s.ForeignFacilityId);
        await q.ExecuteNonQueryAsync();
        await RejectedAsync(s.Manager, HttpMethod.Post, $"/api/ledger/corrections/{correction}/reconcile", Review(s, original, replacement));
        Assert.Equal(0m, Quantity(await s.LotAsync(source)));
        Assert.Equal(1400m, Quantity(await s.LotAsync(Output(original, 1))));
    }

    [Fact]
    public async Task Existing_transferred_output_can_still_be_replaced_at_its_reconciled_assigned_facility()
    {
        using var s = await CreateAsync(factory);
        foreach (var label in new[] { "operator", "manager" })
            await SendAsync(s.Admin, HttpMethod.Post, "/api/ledger/assignments", new
            { userId = s.Accounts[label].User.Id, facilityId = s.ForeignFacilityId });
        var source = Lots(await s.ReceiptAsync("10"))[0];
        var original = await s.CommitAsync(await s.DraftAsync("DRYING", [(source, "10")], [("DRIED_PADDY", "10")]));
        await s.TransferAsync(Output(original), "10", to: s.ForeignLocationId);
        var correction = Guid.NewGuid();
        await SendAsync(s.Operator, HttpMethod.Post, "/api/ledger/corrections", new
        { id = correction, operationId = original.GetProperty("id").GetGuid(), reason = "Synthetic transferred output review" });
        var id = Guid.NewGuid();
        await SendAsync(s.Operator, HttpMethod.Post, "/api/ledger/operations",
            s.OperationBody(id, "DRYING", [(source, "10")], [("DRIED_PADDY", "10")], outputLocationId: s.ForeignLocationId));
        var replacement = await GetAsync(s.Operator, $"/api/ledger/operations/{id}");
        await SendAsync(s.Manager, HttpMethod.Post, $"/api/ledger/corrections/{correction}/reconcile", new
        {
            evidenceId = s.EvidenceId, reason = "Synthetic exact recorded position after authorized transfer",
            replacementOperationId = id, replacementVersion = replacement.GetProperty("version").GetString(),
            reconciliation = new[] { new { lotId = Output(original), locationId = s.ForeignLocationId, quantityKg = "10" } }
        });
        await SendAsync(s.Operator, HttpMethod.Post, $"/api/ledger/corrections/{correction}/commit", new { replacementOperationId = id });
        Assert.Equal(0m, Quantity(await s.LotAsync(source)));
        Assert.Equal(0m, Quantity(await s.LotAsync(Output(original))));
        Assert.Equal(10m, Quantity(await s.LotAsync(Output(replacement))));
    }

    [Fact]
    public async Task Hold_on_original_output_after_review_still_blocks_location_correction_commit()
    {
        using var s = await CreateAsync(factory);
        var (source, original, correction, replacement) = await PrepareAsync(s);
        await SendAsync(s.Manager, HttpMethod.Post, $"/api/ledger/corrections/{correction}/reconcile", Review(s, original, replacement));
        await s.HoldAsync(Output(original, 1));
        await RejectedAsync(s.Operator, HttpMethod.Post, $"/api/ledger/corrections/{correction}/commit",
            new { replacementOperationId = replacement.GetProperty("id").GetGuid() });
        Assert.Equal(0m, Quantity(await s.LotAsync(source)));
        Assert.Equal(1400m, Quantity(await s.LotAsync(Output(original, 1))));
    }

    private static async Task<(Guid Source, JsonElement Original, Guid Correction, JsonElement Replacement)> PrepareAsync(LedgerScenario s)
    {
        var raw = Lots(await s.ReceiptAsync("14000"))[0];
        var source = Output(await s.CommitAsync(await s.DraftAsync("DRYING", [(raw, "14000")], [("DRIED_PADDY", "14000")])));
        var original = await s.CommitAsync(await s.DraftAsync("MILLING", [(source, "14000")],
            [("HEAD_RICE", "8400"), ("BROKEN_RICE", "1400"), ("BRAN", "1120"), ("HUSK", "2800")], "280"));
        var correction = Guid.NewGuid();
        await SendAsync(s.Operator, HttpMethod.Post, "/api/ledger/corrections", new
        {
            id = correction, operationId = original.GetProperty("id").GetGuid(), reason = "Synthetic wrong broken-rice output location"
        });
        var id = Guid.NewGuid();
        await SendAsync(s.Operator, HttpMethod.Post, "/api/ledger/operations", new
        {
            id, ownerId = s.OwnerId, facilityId = s.FacilityId, kind = "MILLING", equipmentId = s.EquipmentId,
            occurredAt = DateTimeOffset.UtcNow.AddMinutes(-1), inputs = original.GetProperty("inputs"),
            outputs = original.GetProperty("outputs").EnumerateArray().Select((o, index) => new
            {
                id = Guid.NewGuid(), originalLotId = o.GetProperty("id").GetGuid(), commodityId = s.CommodityId,
                stage = o.GetProperty("stage").GetString(), productIdentity = o.GetProperty("productIdentity").GetString(),
                quantityKg = o.GetProperty("quantityKg").GetString(), locationId = index == 1 ? s.SecondLocationId : s.LocationId
            }).ToArray(), declaredLossKg = "280"
        });
        return (source, original, correction, await GetAsync(s.Operator, $"/api/ledger/operations/{id}"));
    }

    private static async Task MigrateCliAsync(ApiFactory target)
    {
        var assembly = typeof(CorrectionOutputLocationTests).Assembly.Location;
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true,
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var argument in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(assembly, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(assembly, ".deps.json"), typeof(Program).Assembly.Location, "--migrate" })
            start.ArgumentList.Add(argument);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Testing";
        start.Environment["DOTNET_ENVIRONMENT"] = "Testing";
        start.Environment["ConnectionStrings__GrainLedger"] = target.RuntimeConnectionString;
        start.Environment["ConnectionStrings__GrainLedgerMigration"] = target.OwnerConnectionString;
        start.Environment["Ledger__RuntimeRole"] = "grainledger_test_runtime";
        start.Environment["Authentication__Jwt__SigningKey"] = "integration-test-only-signing-key-at-least-thirty-two-bytes";
        start.Environment["Authentication__Jwt__Issuer"] = "GrainLedger";
        start.Environment["Authentication__Jwt__Audience"] = "GrainLedger.Api";
        start.Environment["Logging__LogLevel__Default"] = "Warning";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start isolated migration CLI.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw new TimeoutException("Migration CLI exceeded 60 seconds."); }
        Assert.True(process.ExitCode == 0, $"Isolated migration CLI failed: {await stdout}\n{await stderr}");
    }

    private static JsonObject Review(LedgerScenario s, JsonElement original, JsonElement replacement) => JsonSerializer.SerializeToNode(new
    {
        evidenceId = s.EvidenceId, reason = "Synthetic recorded source positions verified; broken-rice destination corrected",
        replacementOperationId = replacement.GetProperty("id").GetGuid(), replacementVersion = replacement.GetProperty("version").GetString(),
        reconciliation = original.GetProperty("outputs").EnumerateArray().Select(o => new
        {
            lotId = o.GetProperty("id").GetGuid(), locationId = s.LocationId, quantityKg = o.GetProperty("quantityKg").GetString()
        }).ToArray()
    })!.AsObject();
}
