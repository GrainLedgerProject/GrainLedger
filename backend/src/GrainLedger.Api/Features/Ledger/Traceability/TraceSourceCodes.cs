using System.Text.Json.Nodes;
using Npgsql;

namespace GrainLedger.Api.Features.Ledger;

internal static class TraceSourceCodes
{
    internal static async Task<Dictionary<Guid, string>> ReadAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ownerId, Guid[] sourceIds, CancellationToken ct)
    {
        var codes = new Dictionary<Guid, string>();
        if (sourceIds.Length == 0) return codes;
        await using var command = new NpgsqlCommand("SELECT id, code FROM grainledger.ledger_lots WHERE owner_id=$1 AND id=ANY($2)", connection, transaction);
        command.Parameters.AddWithValue(ownerId);
        command.Parameters.AddWithValue(sourceIds);
        await using var rows = await command.ExecuteReaderAsync(ct);
        while (await rows.ReadAsync(ct)) codes.Add(rows.GetGuid(0), rows.GetString(1));
        return codes;
    }

    internal static void AddToContributions(JsonObject graph, IReadOnlyDictionary<Guid, string> codes)
    {
        foreach (var lot in graph["lots"]!.AsArray())
        {
            if (lot!["contributions"] is not JsonArray contributions) continue;
            foreach (var contribution in contributions)
            {
                var id = contribution!["sourceLotId"]!.GetValue<Guid>();
                contribution["sourceLotCode"] = codes.GetValueOrDefault(id);
            }
        }
    }
}
