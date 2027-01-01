using GrainLedger.Api.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261229100000_CaptureProcurementSchedule")]
public sealed class CaptureProcurementSchedule : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE grainledger.capture_crop_milestones
          DROP CONSTRAINT capture_ck_crop_milestone_kind,
          ADD CONSTRAINT capture_ck_crop_milestone_kind CHECK (kind IN
            ('SOWN', 'PLANNED_HARVEST', 'HARVEST_REPORTED', 'PLANNED_PROCUREMENT',
             'PROCUREMENT_PROPOSED', 'PROCUREMENT_COUNTERED',
             'PROCUREMENT_CONFIRMED', 'PROCUREMENT_CANCELLED'));
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DO $$ BEGIN
          IF EXISTS (SELECT 1 FROM grainledger.capture_crop_milestones
            WHERE kind IN ('PROCUREMENT_PROPOSED', 'PROCUREMENT_COUNTERED',
                           'PROCUREMENT_CONFIRMED', 'PROCUREMENT_CANCELLED')) THEN
            RAISE EXCEPTION 'Cannot roll back a procurement schedule with recorded history';
          END IF;
        END $$;
        ALTER TABLE grainledger.capture_crop_milestones
          DROP CONSTRAINT capture_ck_crop_milestone_kind,
          ADD CONSTRAINT capture_ck_crop_milestone_kind CHECK (kind IN
            ('SOWN', 'PLANNED_HARVEST', 'HARVEST_REPORTED', 'PLANNED_PROCUREMENT'));
        """);
}
