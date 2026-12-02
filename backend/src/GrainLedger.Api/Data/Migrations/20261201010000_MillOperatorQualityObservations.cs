using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261201010000_MillOperatorQualityObservations")]
public sealed class MillOperatorQualityObservations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var stream = typeof(MillOperatorQualityObservations).Assembly.GetManifestResourceStream("GrainLedger.Data.Sql.MillOperatorQualityObservations.sql")
            ?? throw new InvalidOperationException("Missing mill operator quality migration resource");
        using var reader = new StreamReader(stream);
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Use a reviewed forward migration to preserve quality history.");
}
