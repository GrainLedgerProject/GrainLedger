using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GrainLedger.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class CapturePreharvestReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "capture_preharvest_policies",
                schema: "grainledger",
                columns: table => new
                {
                    company_id = table.Column<Guid>(type: "uuid", nullable: false),
                    require_review_for_procurement = table.Column<bool>(type: "boolean", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_capture_preharvest_policies", x => x.company_id);
                });

            migrationBuilder.CreateTable(
                name: "capture_preharvest_reviews",
                schema: "grainledger",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    company_id = table.Column<Guid>(type: "uuid", nullable: false),
                    plot_season_id = table.Column<Guid>(type: "uuid", nullable: false),
                    market_id = table.Column<Guid>(type: "uuid", nullable: false),
                    harvest_on = table.Column<DateOnly>(type: "date", nullable: false),
                    status = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    evidence_ref = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    spray_fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    snapshot = table.Column<string>(type: "jsonb", nullable: false),
                    reviewed_by = table.Column<Guid>(type: "uuid", nullable: false),
                    reviewed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_capture_preharvest_reviews", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_capture_preharvest_reviews_company_id_id",
                schema: "grainledger",
                table: "capture_preharvest_reviews",
                columns: new[] { "company_id", "id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_capture_preharvest_reviews_company_id_plot_season_id_review~",
                schema: "grainledger",
                table: "capture_preharvest_reviews",
                columns: new[] { "company_id", "plot_season_id", "reviewed_at" });

            migrationBuilder.Sql("""
                ALTER TABLE grainledger.capture_preharvest_reviews
                  ADD CONSTRAINT capture_fk_preharvest_plot_season
                  FOREIGN KEY (company_id, plot_season_id)
                  REFERENCES grainledger.capture_plot_seasons(company_id, id) ON DELETE RESTRICT,
                  ADD CONSTRAINT capture_fk_preharvest_market
                  FOREIGN KEY (market_id)
                  REFERENCES grainledger.catalog_markets(id) ON DELETE RESTRICT,
                  ADD CONSTRAINT capture_fk_preharvest_reviewer
                  FOREIGN KEY (reviewed_by)
                  REFERENCES grainledger.identity_users("Id") ON DELETE RESTRICT;
                ALTER TABLE grainledger.capture_preharvest_policies
                  ADD CONSTRAINT capture_fk_preharvest_policy_company
                  FOREIGN KEY (company_id)
                  REFERENCES grainledger.identity_organizations("Id") ON DELETE RESTRICT;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Preharvest review history needs a reviewed forward migration.");
        }
    }
}
