using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;
using static GrainLedger.Api.IntegrationTests.LedgerScenario;

namespace GrainLedger.Api.IntegrationTests;

internal static class HistoricalCaptureData
{
    public static async Task<JsonElement> ReceiptAsync(LedgerScenario s, string quantity, bool hasRiceVariety)
    {
        var farmer = Guid.NewGuid(); var plot = Guid.NewGuid(); var season = Guid.NewGuid(); var plotSeason = Guid.NewGuid();
        var procurement = Guid.NewGuid(); var item = Guid.NewGuid(); var source = Guid.NewGuid(); var lot = Guid.NewGuid();
        var captureEvent = Guid.NewGuid(); var operation = Guid.NewGuid();
        var actor = s.Accounts["purchaser"].User.Id;
        var now = DateTimeOffset.UtcNow;
        var time = new DateTimeOffset(now.Ticks - now.Ticks % 10, TimeSpan.Zero);
        await using var db = new NpgsqlConnection(s.Factory.OwnerConnectionString);
        await db.OpenAsync();
        await using var transaction = await db.BeginTransactionAsync();
        await Exec(db, "INSERT INTO grainledger.capture_farmers(id,company_id,code,name,created_at) VALUES ($1,$2,'HISTORICAL','Farmer',now())", farmer, s.OwnerId);
        await Exec(db, "INSERT INTO grainledger.capture_plots(id,company_id,farmer_id,code,boundary_geojson,area_ha) VALUES ($1,$2,$3,'HISTORICAL','{}',1)", plot, s.OwnerId, farmer);
        await Exec(db, "INSERT INTO grainledger.capture_crop_seasons(id,company_id,name,starts_on,ends_on) VALUES ($1,$2,'Historical',current_date,current_date)", season, s.OwnerId);
        if (hasRiceVariety)
            await Exec(db, "INSERT INTO grainledger.capture_plot_seasons(id,company_id,plot_id,season_id,rice_variety,rice_variety_id,created_by) VALUES ($1,$2,$3,$4,'ST25',$5,$6)", plotSeason, s.OwnerId, plot, season, s.RiceVarietyId, actor);
        else
            await Exec(db, "INSERT INTO grainledger.capture_plot_seasons(id,company_id,plot_id,season_id,rice_variety,created_by) VALUES ($1,$2,$3,$4,'ST25',$5)", plotSeason, s.OwnerId, plot, season, actor);
        await using var reserve = new NpgsqlCommand("SELECT grainledger.ledger_reserve_source_lot_code($1,$2,$3,$4)", db);
        foreach (var value in new[] { actor, s.OwnerId, procurement, lot }) reserve.Parameters.AddWithValue(value);
        var lotCode = (string)(await reserve.ExecuteScalarAsync())!;
        var snapshot = new {
            Id = procurement, Code = "HISTORICAL", FarmerId = farmer, CollectionSiteId = s.FacilityId,
            ReceivingLocationId = s.LocationId, CommodityId = s.CatalogCommodityId, Status = "PENDING_ARRIVAL", ReceivedBy = actor,
            ReceivedAt = time, CapturedAt = time, RecordedAt = time, EventId = captureEvent,
            TotalNetMassKg = quantity, ReceivingVersion = 0,
            Items = new[] { new { Id = item, LineNo = 1, PlotSeasonId = plotSeason, PlotId = plot, SeasonId = season,
                RiceVariety = "ST25", RiceVarietyId = hasRiceVariety ? s.RiceVarietyId : (Guid?)null, MeasuredValue = quantity, MeasuredUnit = "KG",
                NetMassKg = quantity, MoisturePercent = "0", SourceLotId = source, LotId = lot, LotCode = lotCode,
                Stage = "RAW_PADDY", InitialStock = new { LocationId = s.LocationId, ReceivedKg = "0" } } }
        };
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
        var payload = JsonSerializer.Serialize(new { schemaVersion = 2, procurementId = procurement, result = snapshot }, options);
        var result = JsonSerializer.Serialize(snapshot, options);
        await Exec(db, "INSERT INTO grainledger.capture_business_events(id,company_id,actor_id,event_type,occurred_at,recorded_at,correlation_id,payload) VALUES ($1,$2,$3,'PROCUREMENT_COMMITTED',$4,$4,$5,$6::jsonb)", captureEvent, s.OwnerId, actor, time, operation, payload);
        await Exec(db, "INSERT INTO grainledger.capture_procurements(id,company_id,code,farmer_id,collection_site_id,received_by,received_at,status,event_id) VALUES ($1,$2,'HISTORICAL',$3,$4,$5,$6,'COMMITTED',$7)", procurement, s.OwnerId, farmer, s.FacilityId, actor, time, captureEvent);
        await Exec(db, "INSERT INTO grainledger.capture_procurement_items(id,company_id,procurement_id,line_no,plot_season_id,net_mass_kg,measured_value,measured_unit,moisture_percent) VALUES ($1,$2,$3,1,$4,$5::numeric,$5::numeric,'KG',0)", item, s.OwnerId, procurement, plotSeason, quantity);
        await Exec(db, "INSERT INTO grainledger.capture_source_lots(id,company_id,lot_id,procurement_item_id) VALUES ($1,$2,$3,$4)", source, s.OwnerId, lot, item);
        await Exec(db, "INSERT INTO grainledger.capture_offline_operations(company_id,submitted_by,device_id,client_operation_id,payload_hash,payload,captured_at,received_at,status,applied_event_id,result_payload) VALUES ($1,$2,'historical',$3,'historical','{\"operationType\":\"PROCUREMENT_COMMITTED\"}',$4,$4,'APPLIED',$5,$6::jsonb)", s.OwnerId, actor, operation, time, captureEvent, result);
        await Exec(db, "SELECT grainledger.ledger_register_pending_procurement($1,$2)", actor, procurement);
        await transaction.CommitAsync();
        var receipt = JsonSerializer.SerializeToElement(new { id = procurement, items = new[] { new { id = item, sourceLotId = source, lotId = lot, measuredValue = quantity, measuredUnit = "KG" } } });
        await s.ConfirmArrivalAsync(receipt);
        return receipt;
    }

    private static async Task Exec(NpgsqlConnection db, string sql, params object[] values)
    {
        await using var command = new NpgsqlCommand(sql, db);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        await command.ExecuteNonQueryAsync();
    }
}
