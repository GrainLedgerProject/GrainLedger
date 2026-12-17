# Procurement actual costs

Costs are recorded against an existing procurement receipt. They do not change receiving, stock, source identity, physical quantities, or settlement. The initial release supports VND only, online input, and the categories PURCHASE, TRANSPORT, HANDLING, and OTHER.

## Access

`procurement-costs.read` and `procurement-costs.write` are assigned to PurchasingStaff and CustomerManager. A purchaser may access only receipts they recorded within their company. A customer manager may access receipts within their company. Mill roles, Administrator and ExportStaff are not financial readers by default. Backend checks the persisted active role and company on each request.

## Routes

| Method | Route | Purpose |
|---|---|---|
| GET | `/api/procurements/{procurementId}/costs?page=1&pageSize=25` | Current revisions, including void records; receipt-wide active totals |
| POST | `/api/procurements/{procurementId}/costs` | Create a cost |
| POST | `/api/procurements/{procurementId}/costs/{costId}/revisions` | Append a revised cost |
| POST | `/api/procurements/{procurementId}/costs/{costId}/void` | Append a void revision |
| GET | `/api/procurements/{procurementId}/costs/{costId}/history` | Paginated immutable revisions, newest first |

Mutations use the Capture envelope: `deviceId`, `clientOperationId`, `capturedAt`, `payloadSchemaVersion: 1`, and `payload`. Retain the same operation ID and request for retries. A different intent with the same ID returns `409 OPERATION_CONFLICT`. Cookie-authenticated writes require the existing CSRF token.

Create payload example, with illustrative values:

```json
{
  "entityId": "<new-cost-uuid>",
  "category": "PURCHASE",
  "procurementItemId": "<receipt-line-uuid>",
  "currency": "VND",
  "unitPricePerKg": "7000",
  "occurredOn": "2026-12-14",
  "description": "Price recorded from purchase document",
  "evidenceRef": "PURCHASE-NOTE-01"
}
```

PURCHASE must identify a line of the same receipt. The server snapshots its procurement `net_mass_kg` and calculates the whole-VND amount using exact decimal units and midpoint rounding away from zero. Do not send `amount` for PURCHASE. A zero unit price requires an explanation. Only one active purchase cost is permitted per line; revise that cost rather than creating another.

TRANSPORT, HANDLING and OTHER omit `procurementItemId` and `unitPricePerKg`, and provide a positive integer-VND `amount` string. OTHER requires a description. All dates must not be in the future according to Vietnam time. Description/reason are limited to 2,000 characters and evidenceRef to 500. An evidence reference does not itself upload or validate a document.

Revision payload is a complete replacement of editable financial details: `expectedVersion`, `currency`, `unitPricePerKg` or `amount`, `occurredOn`, optional `description`/`evidenceRef`, and mandatory `reason`. Category, receipt, line and quantity basis do not change. Void payload contains `expectedVersion` and `reason`; it retains the financial facts in history. Stale versions return `412 COST_STALE`. A void record cannot be revised.

## Responses and totals

Money and quantity values are strings, never JSON floating-point numbers. An item contains `id`, `procurementId`, `procurementItemId`, `category`, `status`, `version`, `action`, `currency`, `quantityBasisKg`, `unitPricePerKg`, `amount`, `occurredOn`, `description`, `evidenceRef`, `reason`, `recordedBy` and `recordedAt`.

The list returns `items`, paging fields, `purchaseTotal`, `additionalTotal`, `recordedTotal`, `purchaseLineCount`, `totalLineCount`, and `completeness`. Totals cover the entire authorized receipt, not the current page, and exclude void costs. Completeness describes **purchase-line coverage**: NOT_RECORDED, PARTIAL or COMPLETE. Additional expenses do not prove that every purchase line has a price, and missing costs are not treated as recorded zero.

Receiving a different physical weight does not automatically recalculate costs or settle a payment. Adjustments require a new recorded revision with a reason. Automatic warehouse charges, allocation to processing outputs, tax calculations, discounts, FX, invoices, debt and payments remain outside this feature.
