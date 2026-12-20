using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GrainLedger.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class CapturePesticideProductReferences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "capture_pesticide_products",
                schema: "grainledger",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    company_id = table.Column<Guid>(type: "uuid", nullable: false),
                    market_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    category = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    source_reference = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    is_archived = table.Column<bool>(type: "boolean", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    recorded_by = table.Column<Guid>(type: "uuid", nullable: false),
                    recorded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_capture_pesticide_products", x => x.id);
                    table.ForeignKey(
                        name: "FK_capture_pesticide_products_catalog_markets_market_id",
                        column: x => x.market_id,
                        principalSchema: "grainledger",
                        principalTable: "catalog_markets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "capture_pesticide_product_ingredients",
                schema: "grainledger",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    company_id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_id = table.Column<Guid>(type: "uuid", nullable: false),
                    substance_id = table.Column<Guid>(type: "uuid", nullable: false),
                    concentration = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    concentration_unit = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_capture_pesticide_product_ingredients", x => x.id);
                    table.ForeignKey(
                        name: "FK_capture_pesticide_product_ingredients_capture_pesticide_pro~",
                        column: x => x.product_id,
                        principalSchema: "grainledger",
                        principalTable: "capture_pesticide_products",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_capture_pesticide_product_ingredients_catalog_active_substa~",
                        column: x => x.substance_id,
                        principalSchema: "grainledger",
                        principalTable: "catalog_active_substances",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "capture_pesticide_product_uses",
                schema: "grainledger",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    company_id = table.Column<Guid>(type: "uuid", nullable: false),
                    product_id = table.Column<Guid>(type: "uuid", nullable: false),
                    target_pest = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    max_amount_per_ha = table.Column<decimal>(type: "numeric(20,6)", precision: 20, scale: 6, nullable: false),
                    product_unit = table.Column<string>(type: "character varying(4)", maxLength: 4, nullable: false),
                    phi_days = table.Column<int>(type: "integer", nullable: true),
                    phi_simulated = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_capture_pesticide_product_uses", x => x.id);
                    table.ForeignKey(
                        name: "FK_capture_pesticide_product_uses_capture_pesticide_products_p~",
                        column: x => x.product_id,
                        principalSchema: "grainledger",
                        principalTable: "capture_pesticide_products",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_capture_pesticide_product_ingredients_product_id_substance_~",
                schema: "grainledger",
                table: "capture_pesticide_product_ingredients",
                columns: new[] { "product_id", "substance_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_capture_pesticide_product_ingredients_substance_id",
                schema: "grainledger",
                table: "capture_pesticide_product_ingredients",
                column: "substance_id");

            migrationBuilder.CreateIndex(
                name: "IX_capture_pesticide_product_uses_product_id_target_pest",
                schema: "grainledger",
                table: "capture_pesticide_product_uses",
                columns: new[] { "product_id", "target_pest" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_capture_pesticide_products_company_id_market_id_name",
                schema: "grainledger",
                table: "capture_pesticide_products",
                columns: new[] { "company_id", "market_id", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_capture_pesticide_products_market_id",
                schema: "grainledger",
                table: "capture_pesticide_products",
                column: "market_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "capture_pesticide_product_ingredients",
                schema: "grainledger");

            migrationBuilder.DropTable(
                name: "capture_pesticide_product_uses",
                schema: "grainledger");

            migrationBuilder.DropTable(
                name: "capture_pesticide_products",
                schema: "grainledger");
        }
    }
}
