using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261219120000_RecordFarmerSprayWithoutReview")]
public sealed class RecordFarmerSprayWithoutReview : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE grainledger.capture_farmer_spray_submissions
          DROP CONSTRAINT capture_farmer_spray_submissions_status_check,
          DROP CONSTRAINT capture_farmer_spray_submissions_check,
          ADD CONSTRAINT capture_farmer_spray_submissions_status_check
            CHECK (status IN ('DRAFT','SUBMITTED','NEEDS_INFORMATION','ACCEPTED','REJECTED','WITHDRAWN','RECORDED')),
          ADD CONSTRAINT capture_farmer_spray_submissions_check
            CHECK (
              (status NOT IN ('ACCEPTED','RECORDED') AND official_declaration_id IS NULL)
              OR (status IN ('ACCEPTED','RECORDED') AND (
                official_declaration_id IS NOT NULL
                OR payload @> '{"noSpraysConfirmed":true,"items":[]}'::jsonb
              ))
            );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Recorded Farmer declarations require a reviewed rollback.");
}
