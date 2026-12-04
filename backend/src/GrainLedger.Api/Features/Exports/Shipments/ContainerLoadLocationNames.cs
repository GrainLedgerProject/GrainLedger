using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Exports;

public static partial class ExportModule
{
    // Only resolve IDs returned by the authorized container read, including historical locations.
    private static async Task<JsonObject> ContainerLoadLocationNamesAsync(JsonObject container, AppDbContext db, CancellationToken ct, JsonObject? graph = null)
    {
        var lines = container["loads"]!.AsArray()
            .SelectMany(load => load!["lines"]!.AsArray())
            .Concat(graph is null ? [] : graph["loadingEdges"]!.AsArray().SelectMany(edge => edge!["lines"]!.AsArray()))
            .Select(line => line!.AsObject()).ToArray();
        var ids = lines.Select(line => line["locationId"]!.GetValue<Guid>()).Distinct().ToArray();
        if (ids.Length == 0) return container;

        var labels = await db.Database.SqlQuery<BlendLocationLabel>($"""
            SELECT location.id AS "Id", location.name AS "Name"
            FROM grainledger.ledger_locations location
            WHERE location.id=ANY({ids})
            """).ToListAsync(ct);
        var names = labels.ToDictionary(label => label.Id, label => label.Name);
        foreach (var line in lines)
            line["locationName"] = names.GetValueOrDefault(line["locationId"]!.GetValue<Guid>());
        return container;
    }
}
