using GrainLedger.Api.Features.Ledger;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Exports;

public static partial class ExportModule
{
    private static async Task<Func<ResidueResult, bool>> WorkflowResidueScopeAsync(ExportOrder order,
        IReadOnlyList<ResidueResult>? bounds, IEnumerable<string> productIdentities, AppDbContext db, CancellationToken ct)
    {
        // Results come from the scoped source-lab graph, never from request-supplied
        // commodity labels. Retain the physical commodity and stage in the evidence.
        var ids = (bounds ?? []).Select(x => x.CommodityId).Append(order.CommodityId).Distinct().ToArray();
        var codes = await db.Commodities.AsNoTracking().Where(x => ids.Contains(x.Id))
            .ToDictionaryAsync(x => x.Id, x => x.Code, ct);
        var products = productIdentities.ToHashSet(StringComparer.Ordinal);
        return bound => bound.CommodityId == order.CommodityId ||
            (products.Contains(bound.ProductIdentity) &&
            ExportProductMatch.IsResidueForProduct(bound, bound.CommodityId, order.CommodityId,
                codes.GetValueOrDefault(order.CommodityId), codes, bound.ProductIdentity, allowBagged: true));
    }
}
