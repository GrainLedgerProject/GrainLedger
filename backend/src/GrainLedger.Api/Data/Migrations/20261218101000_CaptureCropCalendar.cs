using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GrainLedger.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class CaptureCropCalendar : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                ALTER TABLE grainledger.capture_procurement_items
                  DROP CONSTRAINT capture_ck_procurement_preharvest_pair,
                  ADD CONSTRAINT capture_ck_procurement_preharvest_pair
                    CHECK (preharvest_review_id IS NULL OR harvested_on IS NOT NULL);
                """);
            migrationBuilder.CreateTable(
                name: "capture_crop_milestones",
                schema: "grainledger",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    company_id = table.Column<Guid>(type: "uuid", nullable: false),
                    plot_season_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    date = table.Column<DateOnly>(type: "date", nullable: false),
                    evidence_ref = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    recorded_by = table.Column<Guid>(type: "uuid", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_capture_crop_milestones", x => x.id);
                    table.CheckConstraint("capture_ck_crop_milestone_kind", "kind IN ('SOWN', 'PLANNED_HARVEST', 'HARVEST_REPORTED', 'PLANNED_PROCUREMENT')");
                    table.ForeignKey(
                        name: "FK_capture_crop_milestones_capture_plot_seasons_plot_season_id",
                        column: x => x.plot_season_id,
                        principalSchema: "grainledger",
                        principalTable: "capture_plot_seasons",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "capture_ux_crop_milestones_revision",
                schema: "grainledger",
                table: "capture_crop_milestones",
                columns: new[] { "company_id", "plot_season_id", "kind", "revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_capture_crop_milestones_plot_season_id",
                schema: "grainledger",
                table: "capture_crop_milestones",
                column: "plot_season_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Restoring the old constraint requires any date-only PRC rows to be resolved first.
            migrationBuilder.Sql("""
                ALTER TABLE grainledger.capture_procurement_items
                  DROP CONSTRAINT capture_ck_procurement_preharvest_pair,
                  ADD CONSTRAINT capture_ck_procurement_preharvest_pair
                    CHECK ((preharvest_review_id IS NULL AND harvested_on IS NULL) OR
                           (preharvest_review_id IS NOT NULL AND harvested_on IS NOT NULL));
                """);
            migrationBuilder.DropTable(
                name: "capture_crop_milestones",
                schema: "grainledger");
        }
    }
}
