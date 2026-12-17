using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261217120000_ResiduePolicyPacks")]
public partial class ResiduePolicyPacks : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        const string name = "GrainLedger.Data.Sql.ResiduePolicyPacks.sql";
        using var stream = typeof(ResiduePolicyPacks).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Missing migration resource: {name}");
        using var reader = new StreamReader(stream);
        migrationBuilder.Sql(reader.ReadToEnd());
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        throw new NotSupportedException("Composable residue policy packs cannot be rolled back to Schema-2 profiles.");
}
