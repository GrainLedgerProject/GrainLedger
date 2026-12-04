using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261204000000_ResidueRiskTargetLabels")]
public sealed class ResidueRiskTargetLabels : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        using var stream = typeof(ResidueRiskTargetLabels).Assembly.GetManifestResourceStream("GrainLedger.Data.Sql.ResidueRiskTargetLabels.sql")
            ?? throw new InvalidOperationException("Missing residue risk target label migration resource");
        using var reader = new StreamReader(stream);
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migrationBuilder) => throw new NotSupportedException("Preserve residue history with a forward migration.");
}
