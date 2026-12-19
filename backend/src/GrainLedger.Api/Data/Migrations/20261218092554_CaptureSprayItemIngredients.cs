using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GrainLedger.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class CaptureSprayItemIngredients : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "capture_spray_item_ingredients",
                schema: "grainledger",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    company_id = table.Column<Guid>(type: "uuid", nullable: false),
                    spray_item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    substance_id = table.Column<Guid>(type: "uuid", nullable: false),
                    label_concentration = table.Column<decimal>(type: "numeric(24,12)", precision: 24, scale: 12, nullable: true),
                    label_concentration_unit = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_capture_spray_item_ingredients", x => x.id);
                    table.ForeignKey(
                        name: "FK_capture_spray_item_ingredients_capture_spray_items_spray_it~",
                        column: x => x.spray_item_id,
                        principalSchema: "grainledger",
                        principalTable: "capture_spray_items",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_capture_spray_item_ingredients_catalog_active_substances_su~",
                        column: x => x.substance_id,
                        principalSchema: "grainledger",
                        principalTable: "catalog_active_substances",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "capture_ux_spray_item_ingredients_item_substance",
                schema: "grainledger",
                table: "capture_spray_item_ingredients",
                columns: new[] { "spray_item_id", "substance_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_capture_spray_item_ingredients_company_id_spray_item_id",
                schema: "grainledger",
                table: "capture_spray_item_ingredients",
                columns: new[] { "company_id", "spray_item_id" });

            migrationBuilder.CreateIndex(
                name: "IX_capture_spray_item_ingredients_substance_id",
                schema: "grainledger",
                table: "capture_spray_item_ingredients",
                column: "substance_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "capture_spray_item_ingredients",
                schema: "grainledger");
        }
    }
}
