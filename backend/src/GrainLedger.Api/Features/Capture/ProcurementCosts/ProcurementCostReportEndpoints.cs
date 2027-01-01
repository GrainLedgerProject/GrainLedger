using System.Numerics;
using System.Security.Claims;
using System.Text;
using GrainLedger.Api.Features.Identity;
using Microsoft.EntityFrameworkCore;
using static GrainLedger.Api.Features.Capture.ProcurementCostValues;

namespace GrainLedger.Api.Features.Capture;

public sealed record ProcurementCostReportRow(Guid ProcurementId, string ProcurementCode, DateTimeOffset ReceivedAt,
    string RegisteredMassKg, int LineCount, int PricedLineCount, string PurchaseVnd,
    string TransportVnd, string HandlingVnd, string OtherVnd, string RecordedTotalVnd);

public sealed record ProcurementCostReportResponse(Guid FarmerId, string FarmerCode, string FarmerName,
    Guid SeasonId, string SeasonName, string RegisteredMassKg, int LineCount, int PricedLineCount,
    string PurchaseVnd, string TransportVnd, string HandlingVnd, string OtherVnd,
    string RecordedTotalVnd, string? RecordedCostPerKgVnd, string Completeness,
    IReadOnlyList<ProcurementCostReportRow> Items, int Page, int PageSize, int TotalCount, bool HasMore);

public static partial class ProcurementCostEndpoints
{
    internal sealed record MassShare(Guid ItemId, int LineNo, decimal MassKg);
    private sealed class ReportItemAmounts
    {
        public decimal Purchase;
        public decimal Transport;
        public decimal Handling;
        public decimal Other;
        public bool Priced;
    }

    internal static Dictionary<Guid, decimal> AllocateByMass(decimal amount, IReadOnlyList<MassShare> shares)
    {
        var masses = shares.Select(x => new BigInteger(x.MassKg * 1_000_000m)).ToArray();
        var totalMass = masses.Aggregate(BigInteger.Zero, (sum, mass) => sum + mass);
        var wholeAmount = new BigInteger(amount);
        var allocations = new BigInteger[shares.Count];
        var remainders = new BigInteger[shares.Count];
        for (var index = 0; index < shares.Count; index++)
            allocations[index] = BigInteger.DivRem(wholeAmount * masses[index], totalMass, out remainders[index]);
        var remaining = (int)(wholeAmount - allocations.Aggregate(BigInteger.Zero, (sum, value) => sum + value));
        foreach (var index in Enumerable.Range(0, shares.Count)
            .OrderByDescending(x => remainders[x]).ThenBy(x => shares[x].LineNo).ThenBy(x => shares[x].ItemId)
            .Take(remaining)) allocations[index]++;
        return shares.Select((share, index) => (share.ItemId, Amount: (decimal)allocations[index]))
            .ToDictionary(x => x.ItemId, x => x.Amount);
    }

    private static Task<IResult> ReportAsync(Guid? farmerId, Guid? seasonId, DateOnly? from, DateOnly? to,
        int? page, int? pageSize, ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
        ReportCoreAsync(farmerId, seasonId, from, to, page, pageSize, false, principal, db, ct);

    private static Task<IResult> ExportReportAsync(Guid? farmerId, Guid? seasonId, DateOnly? from, DateOnly? to,
        ClaimsPrincipal principal, AppDbContext db, CancellationToken ct) =>
        ReportCoreAsync(farmerId, seasonId, from, to, 1, 25, true, principal, db, ct);

    private static string CsvCell(string? value)
    {
        var safe = value ?? "";
        if (safe.Length > 0 && safe[0] is '=' or '+' or '-' or '@') safe = "'" + safe;
        return "\"" + safe.Replace("\"", "\"\"") + "\"";
    }

    private static byte[] CsvBytes(ProcurementCostReportResponse report, IReadOnlyList<ProcurementCostReportRow> rows)
    {
        var csv = new StringBuilder("farmerCode,farmerName,seasonName,procurementCode,receivedAt,registeredMassKg,lineCount,pricedLineCount,purchaseVnd,transportVnd,handlingVnd,otherVnd,recordedTotalVnd\r\n");
        foreach (var row in rows)
        {
            csv.AppendJoin(',', new[] { report.FarmerCode, report.FarmerName, report.SeasonName,
                row.ProcurementCode, row.ReceivedAt.ToString("O"), row.RegisteredMassKg,
                row.LineCount.ToString(), row.PricedLineCount.ToString(), row.PurchaseVnd,
                row.TransportVnd, row.HandlingVnd, row.OtherVnd, row.RecordedTotalVnd }.Select(CsvCell));
            csv.Append("\r\n");
        }
        csv.AppendJoin(',', new[] { report.FarmerCode, report.FarmerName, report.SeasonName,
            "TOTAL", "", report.RegisteredMassKg, report.LineCount.ToString(), report.PricedLineCount.ToString(),
            report.PurchaseVnd, report.TransportVnd, report.HandlingVnd, report.OtherVnd,
            report.RecordedTotalVnd }.Select(CsvCell));
        csv.Append("\r\n");
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csv.ToString())];
    }

    private static async Task<IResult> ReportCoreAsync(Guid? farmerId, Guid? seasonId, DateOnly? from, DateOnly? to,
        int? page, int? pageSize, bool csv,
        ClaimsPrincipal principal, AppDbContext db, CancellationToken ct)
    {
        if (farmerId is null || farmerId == Guid.Empty || seasonId is null || seasonId == Guid.Empty ||
            !PageValues(page, pageSize, out var p, out var size) || from.HasValue != to.HasValue ||
            (from.HasValue && (from > to || to!.Value.Year == 9999 || to.Value.DayNumber - from.Value.DayNumber > 366)))
            return Invalid("query", "Select a Farmer and crop season, and use valid pagination.");
        var startUtc = from.HasValue ? new DateTimeOffset(from.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime() : (DateTimeOffset?)null;
        var endUtc = to.HasValue ? new DateTimeOffset(to.Value.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(7)).ToUniversalTime() : (DateTimeOffset?)null;
        if (!Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var actorId)) return Results.Forbid();
        var actor = await db.Users.AsNoTracking().Where(x => x.Id == actorId && x.IsActive)
            .Select(x => new { x.OrganizationId, x.Role }).SingleOrDefaultAsync(ct);
        if (actor?.OrganizationId is not { } companyId ||
            actor.Role is not (Roles.PurchasingStaff or Roles.CustomerManager) ||
            !await CropSeasonEndpoints.HasPermissionInTransactionAsync(db, actorId, ReadPermission, companyId, ct: ct))
            return Results.Forbid();
        var farmer = await db.Farmers.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.CompanyId == companyId && x.Id == farmerId)
            .Select(x => new { x.Id, x.Code, x.Name }).SingleOrDefaultAsync(ct);
        var season = await db.CropSeasons.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.CompanyId == companyId && x.Id == seasonId)
            .Select(x => new { x.Id, x.Name }).SingleOrDefaultAsync(ct);
        if (farmer is null || season is null) return Results.NotFound();

        var selected = await (from item in db.ProcurementItems.AsNoTracking()
            join plotSeason in db.PlotSeasons.IgnoreQueryFilters().AsNoTracking()
                on new { item.CompanyId, Id = item.PlotSeasonId } equals new { plotSeason.CompanyId, plotSeason.Id }
            join receipt in db.Procurements.AsNoTracking()
                on new { item.CompanyId, Id = item.ProcurementId } equals new { receipt.CompanyId, receipt.Id }
            where item.CompanyId == companyId && receipt.FarmerId == farmerId && plotSeason.SeasonId == seasonId &&
                (startUtc == null || receipt.ReceivedAt >= startUtc) && (endUtc == null || receipt.ReceivedAt < endUtc) &&
                (actor.Role == Roles.CustomerManager || receipt.ReceivedBy == actorId)
            select new { item.Id, item.ProcurementId, item.LineNo, item.NetMassKg,
                receipt.Code, receipt.ReceivedAt }).ToArrayAsync(ct);
        var receiptIds = selected.Select(x => x.ProcurementId).Distinct().ToArray();
        var allItems = await db.ProcurementItems.AsNoTracking()
            .Where(x => x.CompanyId == companyId && receiptIds.Contains(x.ProcurementId))
            .Select(x => new { x.Id, x.ProcurementId, x.LineNo, x.NetMassKg }).ToArrayAsync(ct);
        var sharesByReceipt = allItems.GroupBy(x => x.ProcurementId)
            .ToDictionary(x => x.Key, x => x.Select(item => new MassShare(item.Id, item.LineNo, item.NetMassKg)).ToArray());
        var costs = await (from record in db.Set<ProcurementCostRecord>().AsNoTracking()
            join revision in db.Set<ProcurementCostRevision>().AsNoTracking()
                on new { CostRecordId = record.Id, RevisionNo = record.CurrentRevision }
                equals new { revision.CostRecordId, revision.RevisionNo }
            where record.CompanyId == companyId && revision.CompanyId == companyId &&
                receiptIds.Contains(record.ProcurementId) && record.Status == "ACTIVE"
            select new { record.ProcurementId, record.ProcurementItemId, record.Category, revision.Amount }).ToArrayAsync(ct);
        var selectedIds = selected.Select(x => x.Id).ToHashSet();
        var amounts = selected.ToDictionary(x => x.Id, _ => new ReportItemAmounts());
        foreach (var cost in costs)
        {
            if (cost.Category == "PURCHASE")
            {
                if (cost.ProcurementItemId is { } itemId && amounts.TryGetValue(itemId, out var item))
                { item.Purchase += cost.Amount; item.Priced = true; }
                continue;
            }
            foreach (var (itemId, value) in AllocateByMass(cost.Amount, sharesByReceipt[cost.ProcurementId]))
            {
                if (!selectedIds.Contains(itemId)) continue;
                var item = amounts[itemId];
                switch (cost.Category)
                {
                    case "TRANSPORT": item.Transport += value; break;
                    case "HANDLING": item.Handling += value; break;
                    case "OTHER": item.Other += value; break;
                }
            }
        }
        var groups = selected.GroupBy(x => x.ProcurementId)
            .Select(group =>
            {
                var first = group.First();
                var purchase = group.Sum(x => amounts[x.Id].Purchase);
                var transport = group.Sum(x => amounts[x.Id].Transport);
                var handling = group.Sum(x => amounts[x.Id].Handling);
                var other = group.Sum(x => amounts[x.Id].Other);
                return new ProcurementCostReportRow(group.Key, first.Code, first.ReceivedAt,
                    Number(group.Sum(x => x.NetMassKg)), group.Count(), group.Count(x => amounts[x.Id].Priced),
                    Number(purchase), Number(transport), Number(handling), Number(other),
                    Number(purchase + transport + handling + other));
            }).OrderByDescending(x => x.ReceivedAt).ThenBy(x => x.ProcurementId).ToArray();
        var mass = selected.Sum(x => x.NetMassKg);
        var lineCount = selected.Length;
        var pricedCount = selected.Count(x => amounts[x.Id].Priced);
        var purchaseTotal = selected.Sum(x => amounts[x.Id].Purchase);
        var transportTotal = selected.Sum(x => amounts[x.Id].Transport);
        var handlingTotal = selected.Sum(x => amounts[x.Id].Handling);
        var otherTotal = selected.Sum(x => amounts[x.Id].Other);
        var total = purchaseTotal + transportTotal + handlingTotal + otherTotal;
        var report = new ProcurementCostReportResponse(farmer.Id, farmer.Code, farmer.Name,
            season.Id, season.Name, Number(mass), lineCount, pricedCount,
            Number(purchaseTotal), Number(transportTotal), Number(handlingTotal), Number(otherTotal),
            Number(total), lineCount == pricedCount && mass > 0 ? Number(total / mass) : null,
            pricedCount == 0 ? "NOT_RECORDED" : pricedCount == lineCount ? "COMPLETE" : "PARTIAL",
            groups.Skip((p - 1) * size).Take(size).ToArray(), p, size, groups.Length, (long)p * size < groups.Length);
        if (!csv) return Results.Ok(report);
        if (groups.Length > 10_000) return Invalid("query", "Export is limited to 10,000 receipts; narrow the date range.");
        return Results.File(CsvBytes(report, groups), "text/csv; charset=utf-8",
            $"procurement-costs-{farmer.Id:N}-{season.Id:N}.csv");
    }
}
