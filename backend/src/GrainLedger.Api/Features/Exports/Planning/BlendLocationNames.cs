using System.Text.Json;
using System.Text.Json.Nodes;
using GrainLedger.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Exports;

public static partial class ExportModule
{
    private sealed class BlendLocationLabel
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
    }

    // Display enrichment only. Never rewrite the immutable proposal or its fingerprint.
    private static async Task<JsonElement> BlendAssessmentWithLocationNamesAsync(
        string snapshotJson, Guid company, AppDbContext db, CancellationToken ct)
    {
        var snapshot = JsonNode.Parse(snapshotJson)!;
        if (snapshot["selection"]?["allocations"] is JsonArray allocations)
        {
            var ids = allocations.Select(a => a?["locationId"]?.GetValue<string>())
                .Where(s => Guid.TryParse(s, out _)).Select(s => Guid.Parse(s!)).Distinct().ToArray();
            var labels = ids.Length == 0 ? [] : await db.Database.SqlQuery<BlendLocationLabel>($"""
                SELECT location.id AS "Id", location.name AS "Name"
                FROM grainledger.ledger_locations location
                WHERE location.id=ANY({ids}) AND EXISTS (
                    SELECT 1 FROM grainledger.ledger_positions position
                    JOIN grainledger.ledger_lots lot ON lot.id=position.lot_id
                    WHERE position.location_id=location.id AND lot.owner_id={company})
                """).ToListAsync(ct);
            var names = labels.ToDictionary(l => l.Id, l => l.Name);
            foreach (var allocation in allocations)
                if (allocation is JsonObject row)
                    row["locationName"] = Guid.TryParse(row["locationId"]?.GetValue<string>(), out var id)
                        ? names.GetValueOrDefault(id) : null;
        }
        if (snapshot["assessmentFindings"] is JsonArray findings)
            await AddBlendFindingNamesAsync(findings, db, ct);
        return JsonSerializer.SerializeToElement(snapshot);
    }
}
