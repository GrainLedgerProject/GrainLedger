using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261130000100_MillManagerTransfers")]
public sealed class MillManagerTransfers : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $migration$
        DECLARE definition text; marker text;
        BEGIN
          SELECT pg_get_functiondef('grainledger.ledger_command_before_equipment_retirement(uuid,text,jsonb)'::regprocedure) INTO definition;
          marker := $old$CASE WHEN p->>'holdId' IS NULL THEN ARRAY['MillOperator'] ELSE ARRAY['MillManager'] END$old$;
          IF (length(definition) - length(replace(definition, marker, ''))) / length(marker) <> 4 THEN
            RAISE EXCEPTION 'Unexpected ledger transfer authorization definition';
          END IF;
          EXECUTE replace(definition, marker,
            $new$CASE WHEN p->>'holdId' IS NULL THEN ARRAY['MillOperator','MillManager'] ELSE ARRAY['MillManager'] END$new$);
        END $migration$;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Use a forward migration to preserve ledger transfer contracts.");
}
