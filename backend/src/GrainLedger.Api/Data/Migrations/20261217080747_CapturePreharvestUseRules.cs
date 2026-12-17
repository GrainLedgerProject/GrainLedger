using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GrainLedger.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class CapturePreharvestUseRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "capture_preharvest_use_rules",
                schema: "grainledger",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    company_id = table.Column<Guid>(type: "uuid", nullable: false),
                    market_id = table.Column<Guid>(type: "uuid", nullable: false),
                    substance_id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_name = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    product_unit = table.Column<string>(type: "character varying(4)", maxLength: 4, nullable: false),
                    max_amount_per_ha = table.Column<decimal>(type: "numeric(20,6)", nullable: false),
                    minimum_days_before_harvest = table.Column<int>(type: "integer", nullable: false),
                    decision = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    source_reference = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    effective_from = table.Column<DateOnly>(type: "date", nullable: false),
                    effective_to = table.Column<DateOnly>(type: "date", nullable: false),
                    reviewed_by = table.Column<Guid>(type: "uuid", nullable: false),
                    reviewed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_capture_preharvest_use_rules", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_capture_preharvest_use_rules_company_id_market_id_substance~",
                schema: "grainledger",
                table: "capture_preharvest_use_rules",
                columns: new[] { "company_id", "market_id", "substance_id", "product_name" });
            migrationBuilder.Sql("""
                ALTER TABLE grainledger.capture_preharvest_use_rules
                  ADD CONSTRAINT capture_fk_preharvest_rule_company
                  FOREIGN KEY (company_id) REFERENCES grainledger.identity_organizations("Id") ON DELETE RESTRICT,
                  ADD CONSTRAINT capture_fk_preharvest_rule_market
                  FOREIGN KEY (market_id) REFERENCES grainledger.catalog_markets(id) ON DELETE RESTRICT,
                  ADD CONSTRAINT capture_fk_preharvest_rule_substance
                  FOREIGN KEY (substance_id) REFERENCES grainledger.catalog_active_substances(id) ON DELETE RESTRICT,
                  ADD CONSTRAINT capture_fk_preharvest_rule_reviewer
                  FOREIGN KEY (reviewed_by) REFERENCES grainledger.identity_users("Id") ON DELETE RESTRICT,
                  ADD CONSTRAINT capture_ck_preharvest_rule_decision
                  CHECK (decision IN ('ALLOWED', 'PROHIBITED')),
                  ADD CONSTRAINT capture_ck_preharvest_rule_amount
                  CHECK (max_amount_per_ha > 0 AND minimum_days_before_harvest >= 0),
                  ADD CONSTRAINT capture_ck_preharvest_rule_dates
                  CHECK (effective_from <= effective_to);
                ALTER TABLE grainledger.capture_farmer_spray_submissions
                  DROP CONSTRAINT capture_farmer_spray_submissions_check,
                  ADD CONSTRAINT capture_farmer_spray_submissions_check
                  CHECK (
                    (status <> 'ACCEPTED' AND official_declaration_id IS NULL)
                    OR (status = 'ACCEPTED' AND (
                      official_declaration_id IS NOT NULL
                      OR payload @> '{"noSpraysConfirmed":true,"items":[]}'::jsonb
                    ))
                  );
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Reviewed use rules need a reviewed forward migration.");
        }
    }
}
