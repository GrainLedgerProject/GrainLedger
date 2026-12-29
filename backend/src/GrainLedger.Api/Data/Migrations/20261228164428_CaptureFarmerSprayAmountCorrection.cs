using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GrainLedger.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class CaptureFarmerSprayAmountCorrection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "supersedes_declaration_id",
                schema: "grainledger",
                table: "capture_spray_declarations",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_capture_spray_declarations_company_id_id",
                schema: "grainledger",
                table: "capture_spray_declarations",
                columns: new[] { "company_id", "id" });

            migrationBuilder.CreateIndex(
                name: "capture_ux_spray_declarations_supersedes",
                schema: "grainledger",
                table: "capture_spray_declarations",
                column: "supersedes_declaration_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_capture_spray_declarations_company_id_supersedes_declaratio~",
                schema: "grainledger",
                table: "capture_spray_declarations",
                columns: new[] { "company_id", "supersedes_declaration_id" });

            migrationBuilder.AddForeignKey(
                name: "FK_capture_spray_declarations_capture_spray_declarations_compa~",
                schema: "grainledger",
                table: "capture_spray_declarations",
                columns: new[] { "company_id", "supersedes_declaration_id" },
                principalSchema: "grainledger",
                principalTable: "capture_spray_declarations",
                principalColumns: new[] { "company_id", "id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_capture_spray_declarations_capture_spray_declarations_compa~",
                schema: "grainledger",
                table: "capture_spray_declarations");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_capture_spray_declarations_company_id_id",
                schema: "grainledger",
                table: "capture_spray_declarations");

            migrationBuilder.DropIndex(
                name: "capture_ux_spray_declarations_supersedes",
                schema: "grainledger",
                table: "capture_spray_declarations");

            migrationBuilder.DropIndex(
                name: "IX_capture_spray_declarations_company_id_supersedes_declaratio~",
                schema: "grainledger",
                table: "capture_spray_declarations");

            migrationBuilder.DropColumn(
                name: "supersedes_declaration_id",
                schema: "grainledger",
                table: "capture_spray_declarations");
        }
    }
}
