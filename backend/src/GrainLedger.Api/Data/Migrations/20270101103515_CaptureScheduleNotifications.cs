using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GrainLedger.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class CaptureScheduleNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "capture_notifications",
                schema: "grainledger",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    company_id = table.Column<Guid>(type: "uuid", nullable: false),
                    recipient_user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    plot_season_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_milestone_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    read_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_capture_notifications", x => x.id);
                    table.ForeignKey(
                        name: "FK_capture_notifications_capture_crop_milestones_source_milest~",
                        column: x => x.source_milestone_id,
                        principalSchema: "grainledger",
                        principalTable: "capture_crop_milestones",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_capture_notifications_capture_plot_seasons_plot_season_id",
                        column: x => x.plot_season_id,
                        principalSchema: "grainledger",
                        principalTable: "capture_plot_seasons",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_capture_notifications_identity_users_recipient_user_id",
                        column: x => x.recipient_user_id,
                        principalSchema: "grainledger",
                        principalTable: "identity_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "capture_ix_notifications_recipient_created",
                schema: "grainledger",
                table: "capture_notifications",
                columns: new[] { "recipient_user_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "capture_ux_notifications_recipient_milestone",
                schema: "grainledger",
                table: "capture_notifications",
                columns: new[] { "recipient_user_id", "source_milestone_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_capture_notifications_plot_season_id",
                schema: "grainledger",
                table: "capture_notifications",
                column: "plot_season_id");

            migrationBuilder.CreateIndex(
                name: "IX_capture_notifications_source_milestone_id",
                schema: "grainledger",
                table: "capture_notifications",
                column: "source_milestone_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "capture_notifications",
                schema: "grainledger");
        }
    }
}
