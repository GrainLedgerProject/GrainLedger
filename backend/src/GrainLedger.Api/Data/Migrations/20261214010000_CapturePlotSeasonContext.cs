using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261214010000_CapturePlotSeasonContext")]
public sealed class CapturePlotSeasonContext : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE grainledger.capture_plot_seasons
            ADD COLUMN target_market_id uuid NULL,
            ADD COLUMN commitment_note text NULL,
            ADD CONSTRAINT capture_fk_plot_seasons_target_market FOREIGN KEY(target_market_id)
                REFERENCES grainledger.catalog_markets(id) ON DELETE RESTRICT,
            ADD CONSTRAINT capture_ck_plot_seasons_commitment_note CHECK(commitment_note IS NULL OR char_length(commitment_note)<=2000);
        CREATE INDEX capture_ix_plot_seasons_target_market_id ON grainledger.capture_plot_seasons(target_market_id);
        """);
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Use a reviewed forward migration to preserve recorded context.");
}
