using System.Globalization;
using System.Security.Claims;
using GrainLedger.Api.Features.Identity;
using GrainLedger.Api.Features.Ledger;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Capture;

public static class FarmerOverviewEndpoints
{
    private sealed record Receipt(Guid Id, Guid CompanyId, string Code, DateTimeOffset ReceivedAt, string Status, string CompanyName);

    public static async Task<IResult> GetAsync(int? page, int? pageSize, ClaimsPrincipal principal, AppDbContext db,
        ProcurementLedgerPort ledger, CancellationToken ct)
    {
        var pg = page ?? 1;
        var size = pageSize ?? 25;
        if (pg < 1 || size < 1 || size > 100 || pg > 100000)
            return Results.Problem(statusCode: 400, title: "Invalid pagination.");

        var user = await db.Users.AsNoTracking().Where(x => x.Id == principal.RequiredUserId() && x.IsActive)
            .Select(x => new { x.Role, x.OrganizationId }).SingleOrDefaultAsync(ct);
        if (user is null || user.Role != Roles.Farmer || user.OrganizationId is not null) return Results.Forbid();

        var links = db.Set<FarmerAccessLink>().AsNoTracking()
            .Where(x => x.UserId == principal.RequiredUserId() && x.Status == "ACTIVE");
        var plots = await (from link in links
            join plot in db.Plots.AsNoTracking() on new { link.CompanyId, link.FarmerId } equals new { plot.CompanyId, plot.FarmerId }
            join company in db.Organizations.AsNoTracking() on link.CompanyId equals company.Id
            where !plot.IsDeleted
            orderby company.Name, plot.Code
            select new { plot.Id, plot.CompanyId, CompanyName = company.Name, plot.Code, plot.AreaHa })
            .Distinct().ToArrayAsync(ct);

        var eligible = (from procurement in db.Procurements.AsNoTracking()
            join link in links on new { procurement.CompanyId, procurement.FarmerId } equals new { link.CompanyId, link.FarmerId }
            where procurement.Status == "COMMITTED"
            select procurement).Distinct();
        var totalCount = await eligible.CountAsync(ct);
        var receipts = await (from procurement in eligible
            join company in db.Organizations.AsNoTracking() on procurement.CompanyId equals company.Id
            orderby procurement.ReceivedAt descending, procurement.Id descending
            select new Receipt(procurement.Id, procurement.CompanyId, procurement.Code, procurement.ReceivedAt, procurement.Status, company.Name))
            .Skip((pg - 1) * size).Take(size).ToArrayAsync(ct);

        var eligibleItems = from item in db.ProcurementItems.AsNoTracking()
            join procurement in eligible on item.ProcurementId equals procurement.Id
            where item.CompanyId == procurement.CompanyId
            select item;
        var totalLines = await eligibleItems.CountAsync(ct);
        var purchaseValues = from record in db.Set<ProcurementCostRecord>().AsNoTracking()
            join item in eligibleItems on record.ProcurementItemId equals (Guid?)item.Id
            join revision in db.Set<ProcurementCostRevision>().AsNoTracking()
                on new { CostRecordId = record.Id, RevisionNo = record.CurrentRevision } equals new { revision.CostRecordId, revision.RevisionNo }
            where record.CompanyId == item.CompanyId && revision.CompanyId == item.CompanyId && record.ProcurementId == item.ProcurementId
                && record.Category == "PURCHASE" && record.Status == "ACTIVE" && revision.Currency == "VND"
            select new { item.Id, revision.Amount, revision.UnitPricePerKg };
        var pricedLines = await purchaseValues.CountAsync(ct);
        var recordedValue = await purchaseValues.SumAsync(x => (decimal?)x.Amount, ct) ?? 0;

        var ids = receipts.Select(x => x.Id).ToArray();
        var receivingStatuses = await ledger.GetReceivingStatusesAsync(ids, ct);
        var lines = await (from item in db.ProcurementItems.AsNoTracking()
            join season in db.PlotSeasons.AsNoTracking() on item.PlotSeasonId equals season.Id
            join plot in db.Plots.AsNoTracking() on season.PlotId equals plot.Id
            where ids.Contains(item.ProcurementId) && item.CompanyId == season.CompanyId && plot.CompanyId == item.CompanyId
            orderby item.ProcurementId, item.LineNo
            select new { item.Id, item.ProcurementId, item.LineNo, item.NetMassKg, item.MoisturePercent,
                item.PlotSeasonId, PlotCode = plot.Code, season.RiceVariety }).ToArrayAsync(ct);
        var lineIds = lines.Select(x => x.Id).ToArray();
        var costs = await purchaseValues.Where(x => lineIds.Contains(x.Id)).ToArrayAsync(ct);
        var byLine = costs.ToDictionary(x => x.Id);
        var itemsByReceipt = lines.GroupBy(x => x.ProcurementId).ToDictionary(x => x.Key, x => x.Select(line =>
        {
            var hasCost = byLine.TryGetValue(line.Id, out var cost);
            return new { line.Id, line.LineNo, line.PlotSeasonId, line.PlotCode, line.RiceVariety,
                NetMassKg = line.NetMassKg.ToString("0.000000", CultureInfo.InvariantCulture),
                MoisturePercent = line.MoisturePercent.ToString("0.######", CultureInfo.InvariantCulture),
                UnitPricePerKg = hasCost ? cost!.UnitPricePerKg?.ToString("0.######", CultureInfo.InvariantCulture) : null,
                PurchaseValueVnd = hasCost ? cost!.Amount.ToString("0", CultureInfo.InvariantCulture) : null };
        }).ToArray());
        var rows = receipts.Select(receipt => new { receipt.Id, receipt.CompanyId, receipt.CompanyName, receipt.Code,
            receipt.ReceivedAt, Status = receivingStatuses.GetValueOrDefault(receipt.Id, "PENDING_ARRIVAL"),
            Lines = itemsByReceipt.TryGetValue(receipt.Id, out var receiptLines) ? receiptLines : [] }).ToArray();

        return Results.Ok(new { plots, procurements = rows, page = pg, pageSize = size, totalCount,
            hasMore = (long)pg * size < totalCount,
            purchaseSummary = new { currency = "VND", recordedValue = recordedValue.ToString("0", CultureInfo.InvariantCulture),
                pricedLines, totalLines, completeness = totalLines == 0 || pricedLines == 0 ? "NOT_RECORDED" : pricedLines == totalLines ? "COMPLETE" : "PARTIAL" } });
    }
}
