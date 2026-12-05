using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261130000000_LedgerHistoryEventIdSearch")]
public sealed class LedgerHistoryEventIdSearch : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $migration$
        DECLARE definition text; marker text;
        BEGIN
          SELECT pg_get_functiondef('grainledger.ledger_read_before_mixed_bulk(uuid,text,jsonb)'::regprocedure) INTO definition;
          marker := $old$OR concat_ws(' ',x.code,x.owner_name,x.kind,x.status) ILIKE '%'||(p->>'search')||'%'$old$;
          IF position(marker IN definition)=0 THEN RAISE EXCEPTION 'Unexpected ledger history reader definition'; END IF;
          EXECUTE replace(definition, marker, marker || $new$
                OR action='history' AND x.id::text ILIKE '%'||(p->>'search')||'%'$new$);

          SELECT pg_get_functiondef('grainledger.ledger_read_before_equipment_retirement(uuid,text,jsonb)'::regprocedure) INTO definition;
          marker := $old$concat_ws(' ',event_lot.code,ce.command_kind,ce.action) ILIKE '%'||(p->>'search')||'%'$old$;
          IF position(marker IN definition)=0 THEN RAISE EXCEPTION 'Unexpected custody history reader definition'; END IF;
          EXECUTE replace(definition, marker, marker || $new$ OR ce.event_id::text ILIKE '%'||(p->>'search')||'%'$new$);
        END $migration$;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Use a forward migration to preserve ledger history contracts.");
}
