using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261201000000_CorrectionOutputLocations")]
public sealed class CorrectionOutputLocations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var stream = typeof(CorrectionOutputLocations).Assembly.GetManifestResourceStream("GrainLedger.Data.Sql.CorrectionOutputLocations.sql")
            ?? throw new InvalidOperationException("Missing correction output locations migration resource");
        using var reader = new StreamReader(stream);
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Use a reviewed forward migration to preserve correction history.");
}
