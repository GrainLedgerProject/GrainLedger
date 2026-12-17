using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261215020000_SprayApplicationDetailConstraints")]
public sealed class SprayApplicationDetailConstraints : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE grainledger.capture_spray_items
          DROP CONSTRAINT capture_ck_spray_items_applied_amount,
          DROP CONSTRAINT capture_ck_spray_items_label_concentration;
        ALTER TABLE grainledger.capture_spray_items
          ADD CONSTRAINT capture_ck_spray_items_applied_amount
          CHECK ((applied_amount IS NULL AND applied_unit IS NULL) OR
            (applied_amount IS NOT NULL AND applied_amount > 0 AND applied_unit IS NOT NULL
             AND applied_unit IN ('L','ML','KG','G'))),
          ADD CONSTRAINT capture_ck_spray_items_label_concentration
          CHECK ((label_concentration IS NULL AND label_concentration_unit IS NULL) OR
            (label_concentration IS NOT NULL AND label_concentration > 0
             AND label_concentration_unit IS NOT NULL
             AND label_concentration_unit IN ('G/L','G/KG','MG/L','MG/KG','%')
             AND (label_concentration_unit <> '%' OR label_concentration <= 100)));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE grainledger.capture_spray_items
          DROP CONSTRAINT capture_ck_spray_items_applied_amount,
          DROP CONSTRAINT capture_ck_spray_items_label_concentration;
        ALTER TABLE grainledger.capture_spray_items
          ADD CONSTRAINT capture_ck_spray_items_applied_amount
          CHECK ((applied_amount IS NULL AND applied_unit IS NULL) OR
            (applied_amount > 0 AND applied_unit IN ('L','ML','KG','G'))),
          ADD CONSTRAINT capture_ck_spray_items_label_concentration
          CHECK ((label_concentration IS NULL AND label_concentration_unit IS NULL) OR
            (label_concentration > 0 AND label_concentration_unit IN ('G/L','G/KG','MG/L','MG/KG','%')));
        """);
}
