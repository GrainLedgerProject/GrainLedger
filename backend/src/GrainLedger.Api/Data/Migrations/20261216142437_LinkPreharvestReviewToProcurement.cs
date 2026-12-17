using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GrainLedger.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class LinkPreharvestReviewToProcurement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "harvested_on",
                schema: "grainledger",
                table: "capture_procurement_items",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "preharvest_review_id",
                schema: "grainledger",
                table: "capture_procurement_items",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                ALTER TABLE grainledger.capture_procurement_items
                  ADD CONSTRAINT capture_ck_procurement_preharvest_pair
                    CHECK ((preharvest_review_id IS NULL AND harvested_on IS NULL) OR
                           (preharvest_review_id IS NOT NULL AND harvested_on IS NOT NULL)),
                  ADD CONSTRAINT capture_fk_procurement_preharvest_review
                    FOREIGN KEY (company_id, preharvest_review_id)
                    REFERENCES grainledger.capture_preharvest_reviews(company_id, id) ON DELETE RESTRICT;
                CREATE INDEX capture_ix_procurement_items_preharvest_review_id
                  ON grainledger.capture_procurement_items(preharvest_review_id);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Procurement screening references need a reviewed forward migration.");
        }
    }
}
