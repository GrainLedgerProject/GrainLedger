using GrainLedger.Api.Data;

namespace GrainLedger.Api.Features.Capture;

internal static class CurrentSprayDeclarations
{
    internal static IQueryable<SprayDeclaration> Query(AppDbContext db) =>
        db.SprayDeclarations.Where(spray => !db.SprayDeclarations.Any(replacement =>
            replacement.CompanyId == spray.CompanyId && replacement.SupersedesDeclarationId == spray.Id));
}
