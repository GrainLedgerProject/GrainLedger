using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

internal static class SampleSourceLotCodes
{
    private sealed record SourceLotCode(Guid SourceLotId, string Code);

    public static async Task<Dictionary<Guid, string>> ReadAsync(AppDbContext db, Guid companyId,
        Guid[] sourceLotIds, CancellationToken ct)
    {
        if (sourceLotIds.Length == 0) return [];

        var rows = await db.Database.SqlQuery<SourceLotCode>($"""
            SELECT source.id AS "SourceLotId", line.value->>'LotCode' AS "Code"
            FROM grainledger.capture_source_lots source
            JOIN grainledger.capture_procurement_items item
                ON item.company_id = source.company_id AND item.id = source.procurement_item_id
            JOIN grainledger.capture_procurements receipt
                ON receipt.company_id = item.company_id AND receipt.id = item.procurement_id
            JOIN grainledger.capture_business_events event
                ON event.company_id = receipt.company_id AND event.id = receipt.event_id
                AND event.event_type = 'PROCUREMENT_COMMITTED'
            CROSS JOIN LATERAL jsonb_array_elements(event.payload->'result'->'Items') line
            WHERE source.company_id = {companyId} AND source.id = ANY({sourceLotIds})
                AND line.value->>'Id' = item.id::text AND line.value->>'LotCode' IS NOT NULL
            """).ToListAsync(ct);
        return rows.ToDictionary(x => x.SourceLotId, x => x.Code);
    }
}
