using System.Text.Json;
using System.Text.Json.Nodes;
using GrainLedger.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Exports;

public static partial class ExportModule
{
    private static async Task<JsonElement> BlendFindingsWithNamesAsync(
        IReadOnlyList<BlendAssessmentFinding> findings, AppDbContext db, CancellationToken ct)
    {
        var rows = JsonSerializer.SerializeToNode(findings, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsArray();
        await AddBlendFindingNamesAsync(rows, db, ct);
        return JsonSerializer.SerializeToElement(rows);
    }

    private static async Task AddBlendFindingNamesAsync(JsonArray rows, AppDbContext db, CancellationToken ct)
    {
        Guid[] References(string code) => rows.Where(r => r?["code"]?.GetValue<string>() == code)
            .Select(r => r?["reference"]?.GetValue<string>()).Where(s => Guid.TryParse(s, out _))
            .Select(s => Guid.Parse(s!)).Distinct().ToArray();
        var substanceIds = References("RESIDUE_LIMIT");
        var attributeIds = References("QUALITY_LIMIT");
        var substances = await db.ActiveSubstances.AsNoTracking().Where(s => substanceIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Code, s.Name }).ToDictionaryAsync(s => s.Id, ct);
        var attributes = await db.QualityAttributes.AsNoTracking().Where(a => attributeIds.Contains(a.Id))
            .Select(a => new { a.Id, a.Code, a.Name }).ToDictionaryAsync(a => a.Id, ct);
        foreach (var row in rows.OfType<JsonObject>())
        {
            if (!Guid.TryParse(row["reference"]?.GetValue<string>(), out var id)) continue;
            if (row["code"]?.GetValue<string>() == "RESIDUE_LIMIT" && substances.TryGetValue(id, out var substance))
            {
                row["substanceName"] = substance.Name;
                row["substanceCode"] = substance.Code;
            }
            if (row["code"]?.GetValue<string>() == "QUALITY_LIMIT" && attributes.TryGetValue(id, out var attribute))
            {
                row["attributeName"] = attribute.Name;
                row["attributeCode"] = attribute.Code;
            }
        }
    }
}
