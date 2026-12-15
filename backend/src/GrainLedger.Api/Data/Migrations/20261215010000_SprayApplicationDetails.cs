using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261215010000_SprayApplicationDetails")]
public sealed class SprayApplicationDetails : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<decimal>(name: "treated_area_ha", schema: "grainledger",
            table: "capture_spray_declarations", type: "numeric(12,4)", nullable: true);
        migrationBuilder.AddColumn<decimal>(name: "applied_amount", schema: "grainledger",
            table: "capture_spray_items", type: "numeric(24,12)", nullable: true);
        migrationBuilder.AddColumn<string>(name: "applied_unit", schema: "grainledger",
            table: "capture_spray_items", type: "character varying(20)", maxLength: 20, nullable: true);
        migrationBuilder.AddColumn<decimal>(name: "label_concentration", schema: "grainledger",
            table: "capture_spray_items", type: "numeric(24,12)", nullable: true);
        migrationBuilder.AddColumn<string>(name: "label_concentration_unit", schema: "grainledger",
            table: "capture_spray_items", type: "character varying(20)", maxLength: 20, nullable: true);
        migrationBuilder.Sql("""
            ALTER TABLE grainledger.capture_spray_declarations
              ADD CONSTRAINT capture_ck_spray_declarations_treated_area
              CHECK (treated_area_ha IS NULL OR treated_area_ha > 0);
            ALTER TABLE grainledger.capture_spray_items
              ADD CONSTRAINT capture_ck_spray_items_applied_amount
              CHECK ((applied_amount IS NULL AND applied_unit IS NULL) OR
                (applied_amount > 0 AND applied_unit IN ('L','ML','KG','G')));
            ALTER TABLE grainledger.capture_spray_items
              ADD CONSTRAINT capture_ck_spray_items_label_concentration
              CHECK ((label_concentration IS NULL AND label_concentration_unit IS NULL) OR
                (label_concentration > 0 AND label_concentration_unit IN ('G/L','G/KG','MG/L','MG/KG','%')));
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE grainledger.capture_spray_items
              DROP CONSTRAINT capture_ck_spray_items_label_concentration,
              DROP CONSTRAINT capture_ck_spray_items_applied_amount;
            ALTER TABLE grainledger.capture_spray_declarations
              DROP CONSTRAINT capture_ck_spray_declarations_treated_area;
            """);
        migrationBuilder.DropColumn(name: "label_concentration_unit", schema: "grainledger", table: "capture_spray_items");
        migrationBuilder.DropColumn(name: "label_concentration", schema: "grainledger", table: "capture_spray_items");
        migrationBuilder.DropColumn(name: "applied_unit", schema: "grainledger", table: "capture_spray_items");
        migrationBuilder.DropColumn(name: "applied_amount", schema: "grainledger", table: "capture_spray_items");
        migrationBuilder.DropColumn(name: "treated_area_ha", schema: "grainledger", table: "capture_spray_declarations");
    }
}
