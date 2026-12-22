using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GrainLedger.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace GrainLedger.Api.Features.Exports;

public static partial class ExportModule
{
    private const string PackingListDocumentType = "PACKING_LIST";

    private static async Task<JsonElement> GeneratePackingListAsync(Guid actor, Guid id, ContainerPackingListRequest request,
        AppDbContext db, CancellationToken ct)
    {
        var dossier = await ReadExecutionAsync(actor, id, "dossier", db, ct);
        var detail = await ReadExecutionAsync(actor, id, "detail", db, ct);
        var orderId = dossier.GetProperty("orderId").GetGuid();
        var companyId = dossier.GetProperty("companyId").GetGuid();
        var shipment = await (
            from order in db.Orders.AsNoTracking()
            join exporter in db.Organizations.AsNoTracking() on order.CompanyId equals exporter.Id
            join market in db.Markets.AsNoTracking() on order.MarketId equals market.Id
            join commodity in db.Commodities.AsNoTracking() on order.CommodityId equals commodity.Id
            where order.Id == orderId && order.CompanyId == companyId
            select new
            {
                OrderCode = order.Code, order.ShippingFrom, order.ShippingTo,
                ExporterName = exporter.Name, MarketName = market.Name,
                CommodityName = commodity.Name
            }).SingleAsync(ct);

        var lotCodes = detail.GetProperty("loads").EnumerateArray().SelectMany(load => load.GetProperty("lines").EnumerateArray())
            .Select(line => (Id: line.GetProperty("lotId").GetGuid(), Code: line.GetProperty("lotCode").GetString()!))
            .Distinct().ToDictionary(lot => lot.Id, lot => lot.Code);
        var lines = dossier.GetProperty("lines").EnumerateArray().GroupBy(line => line.GetProperty("lot_id").GetGuid())
            .Select(lot => (Code: lotCodes[lot.Key], Kg: lot.Sum(line => line.GetProperty("quantity_kg").GetDecimal())))
            .OrderBy(lot => lot.Code, StringComparer.Ordinal).ToArray();

        var containerCode = detail.GetProperty("code").GetString()!;
        var containerNumber = dossier.GetProperty("containerNumber").GetString()!;
        var sealNumber = dossier.GetProperty("sealNumber").GetString()!;
        var closedAt = dossier.GetProperty("closedAt").GetDateTimeOffset().ToUniversalTime();
        var shippingWindow = shipment.ShippingFrom == shipment.ShippingTo
            ? DateText(shipment.ShippingFrom)
            : $"{DateText(shipment.ShippingFrom)} – {DateText(shipment.ShippingTo)}";
        var commodityName = WebUtility.HtmlEncode(shipment.CommodityName);
        var rows = string.Concat(lines.Select(lot => $"""
            <tr><td class="mass">{MassText(lot.Kg)}</td><td class="unit">kg</td><td>{commodityName}</td><td>{WebUtility.HtmlEncode(lot.Code)}</td></tr>
            """));

        var html = $$"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <title>Packing List {{WebUtility.HtmlEncode(containerCode)}}</title>
              <style>
                @page {
                  size: Letter;
                  margin: 0.52in;
                  @top-right { content: "Page " counter(page) " of " counter(pages); font: 8.5pt Arial, sans-serif; }
                }
                * { box-sizing: border-box; }
                body {
                  max-width: 7.46in;
                  margin: 0.52in auto;
                  color: #111;
                  font: 10pt/1.35 Arial, sans-serif;
                  print-color-adjust: exact;
                }
                @media screen { body { padding-inline: 12px; } }
                @media print { body { max-width: none; margin: 0; } }
                h1, h2, h3, p, dl, dd { margin: 0; }
                header { display: grid; grid-template-columns: 1fr 2fr 1fr; align-items: end; padding-bottom: 6pt; }
                header p { font-size: 8.5pt; }
                h1 { text-align: center; font-size: 19pt; line-height: 1.08; text-transform: uppercase; }
                h2 {
                  padding: 5pt 8pt;
                  background: #e7e7e7;
                  border-bottom: 0.7pt solid #262626;
                  text-transform: uppercase;
                  font-size: 9.5pt;
                  break-after: avoid;
                }
                main { border: 0.8pt solid #262626; }
                .shipment { display: grid; grid-template-columns: 1fr 1fr; break-inside: avoid; }
                .shipment > div + div { border-left: 0.7pt solid #262626; }
                .shipment section + section { border-top: 0.7pt solid #262626; }
                dl { display: grid; grid-template-columns: minmax(96pt, auto) 1fr; gap: 7pt; padding: 9pt 8pt; }
                dt { color: #343434; font-size: 9pt; }
                dd { font-weight: 600; min-width: 0; overflow-wrap: anywhere; }
                .goods { border-top: 0.7pt solid #262626; }
                table { width: 100%; border-collapse: collapse; table-layout: fixed; font-variant-numeric: tabular-nums; }
                thead { display: table-header-group; }
                tfoot { display: table-row-group; }
                th, td {
                  border-right: 0.7pt solid #262626;
                  border-bottom: 0.7pt solid #262626;
                  padding: 8pt;
                  vertical-align: top;
                  overflow-wrap: anywhere;
                }
                th:last-child, td:last-child { border-right: 0; }
                th { text-align: left; font-size: 9pt; }
                thead th { background: #f3f3f3; }
                tbody tr:nth-child(even) { background: #f5f5f5; }
                .mass { text-align: right; }
                .unit { text-align: center; }
                tfoot th, tfoot td { background: #e7e7e7; border-top: 1pt solid #262626; font-weight: 700; }
                tr, .notes, .approval { break-inside: avoid; }
                .notes { padding: 8pt; font-size: 8.5pt; }
                .notes h3 { margin-bottom: 2pt; font-size: 8.5pt; text-transform: uppercase; }
                .approval { border-top: 0.7pt solid #262626; }
                .declaration, .representative { border-bottom: 0.7pt solid #262626; }
                .declaration { padding: 7pt 8pt; }
                .representative { display: flex; gap: 8pt; align-items: baseline; padding: 9pt 8pt; }
                .signature-fields { display: grid; grid-template-columns: 1.35fr 1fr 1fr; gap: 12pt; padding: 11pt 8pt 12pt; }
                .signature-fields p { display: flex; gap: 5pt; align-items: baseline; }
                .signature-line { flex: 1; min-width: 25pt; height: 14pt; border-bottom: 0.6pt solid #333; }
              </style>
            </head>
            <body>
              <header>
                <p>GrainLedger</p>
                <h1>Packing List</h1>
              </header>
              <main>
                <div class="shipment">
                  <div>
                    <section>
                      <h2>Exporter</h2>
                      <dl><dt>Company name</dt><dd>{{WebUtility.HtmlEncode(shipment.ExporterName)}}</dd></dl>
                    </section>
                    <section>
                      <h2>Destination</h2>
                      <dl><dt>Destination market</dt><dd>{{WebUtility.HtmlEncode(shipment.MarketName)}}</dd></dl>
                    </section>
                    <section>
                      <h2>Export order</h2>
                      <dl>
                        <dt>Export order no.</dt><dd>{{WebUtility.HtmlEncode(shipment.OrderCode)}}</dd>
                        <dt>Planned shipping window</dt><dd>{{shippingWindow}}</dd>
                      </dl>
                    </section>
                  </div>
                  <div>
                    <section>
                      <h2>Container &amp; seal</h2>
                      <dl>
                        <dt>Container number</dt><dd>{{WebUtility.HtmlEncode(containerNumber)}}</dd>
                        <dt>Seal number</dt><dd>{{WebUtility.HtmlEncode(sealNumber)}}</dd>
                        <dt>Internal container code</dt><dd>{{WebUtility.HtmlEncode(containerCode)}}</dd>
                        <dt>Container closed (UTC)</dt><dd>{{closedAt.ToString("dd MMM yyyy, HH:mm", CultureInfo.InvariantCulture)}}</dd>
                      </dl>
                    </section>
                  </div>
                </div>
                <section class="goods" aria-labelledby="goods-title">
                  <h2 id="goods-title">Description of goods</h2>
                  <table aria-label="Loaded goods and net weights">
                    <colgroup><col style="width:22%"><col style="width:12%"><col style="width:38%"><col style="width:28%"></colgroup>
                    <thead><tr><th scope="col" class="mass">Net weight</th><th scope="col" class="unit">Unit</th><th scope="col">Description of goods</th><th scope="col">Loaded lot</th></tr></thead>
                    <tbody>{{rows}}</tbody>
                    <tfoot><tr><td class="mass">{{MassText(lines.Sum(lot => lot.Kg))}}</td><td class="unit">kg</td><th scope="row" colspan="2">Total net weight</th></tr></tfoot>
                  </table>
                </section>
                <section class="notes">
                  <h3>Document basis</h3>
                  <p>Goods and net weights are taken from the load manifest recorded at container closure.</p>
                </section>
                <section class="approval" aria-label="Exporter declaration and signature">
                  <p class="declaration"><strong>I declare that all the information contained in this packing list is true and correct.</strong></p>
                  <p class="representative"><strong>Authorized representative (full name)</strong><span class="signature-line"></span></p>
                  <div class="signature-fields">
                    <p><strong>Signature</strong><span class="signature-line"></span></p>
                    <p><strong>Title</strong><span class="signature-line"></span></p>
                    <p><strong>Date signed</strong><span class="signature-line"></span></p>
                  </div>
                </section>
              </main>
            </body>
            </html>
            """;
        var bytes = Encoding.UTF8.GetBytes(html);
        return PackingListPayload(request, $"Packing-List-{containerCode}.html", "text/html; charset=utf-8",
            bytes, "Generated from the committed closure dossier", Convert.ToHexStringLower(SHA256.HashData(bytes)));

        static string DateText(DateOnly date) => date.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);
        static string MassText(decimal kg) => kg.ToString("#,##0.######", CultureInfo.InvariantCulture);
    }

    private static JsonElement PackingListPayload(ContainerPackingListRequest request, string filename, string contentType,
        byte[] bytes, string reason, string sha256) =>
        PackingListPayload(request, filename, contentType, Convert.ToBase64String(bytes), reason, sha256);

    private static JsonElement PackingListPayload(ContainerPackingListRequest request, string filename, string contentType,
        string base64Content, string reason, string sha256) => JsonSerializer.SerializeToElement(new
        {
            request.OperationId, request.Version, documentType = PackingListDocumentType, filename, contentType,
            content = base64Content, reason, sha256
        }, ContainerJson);
}
