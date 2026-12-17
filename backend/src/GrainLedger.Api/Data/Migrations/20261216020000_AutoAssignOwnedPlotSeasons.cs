using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261216020000_AutoAssignOwnedPlotSeasons")]
public sealed class AutoAssignOwnedPlotSeasons : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        INSERT INTO grainledger.capture_farmer_plot_season_assignments
          (id, company_id, access_link_id, plot_season_id, starts_on, ends_on,
           status, version, assigned_by, assigned_at)
        SELECT gen_random_uuid(), link.company_id, link.id, ps.id,
               season.starts_on, season.ends_on, 'ACTIVE', 1, link.granted_by, now()
        FROM grainledger.capture_farmer_access_links AS link
        JOIN grainledger.capture_plots AS plot
          ON plot.company_id = link.company_id AND plot.farmer_id = link.farmer_id
        JOIN grainledger.capture_plot_seasons AS ps
          ON ps.company_id = plot.company_id AND ps.plot_id = plot.id
        JOIN grainledger.capture_crop_seasons AS season
          ON season.company_id = ps.company_id AND season.id = ps.season_id
        WHERE link.status = 'ACTIVE' AND NOT plot.is_deleted AND NOT ps.is_deleted
          AND NOT EXISTS (
            SELECT 1 FROM grainledger.capture_farmer_plot_season_assignments AS prior
            WHERE prior.access_link_id = link.id AND prior.plot_season_id = ps.id);
        """);

    // Access history and Farmer submissions may reference these rows. Do not delete them on rollback.
    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Automatic Farmer assignments cannot be rolled back safely.");
}
