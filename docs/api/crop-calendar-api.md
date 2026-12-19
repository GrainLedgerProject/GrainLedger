# Crop calendar for a plot-season

The calendar is keyed by `plotSeasonId`, which already links a Farmer's plot to a crop season. A physical procurement remains a separate PRC record; the calendar reads its receipt date and line's `harvestedOn` through that key. It does not create a PRC or stock.

## Recorded and derived dates

| Date | Authoritative record | Who records it |
| --- | --- | --- |
| Sown | `capture_crop_milestones`, `SOWN` | Linked Farmer |
| Planned harvest | `capture_crop_milestones`, `PLANNED_HARVEST` | Linked Farmer |
| Farmer-reported actual harvest | `capture_crop_milestones`, `HARVEST_REPORTED` | Linked Farmer |
| Spray application | `capture_spray_declarations.applied_on` | Accepted Capture declaration |
| Planned procurement appointment | `capture_crop_milestones`, `PLANNED_PROCUREMENT` | Purchasing Staff |
| Actual harvest on a receipt | `capture_procurement_items.harvested_on` | Purchasing Staff on PRC |
| Actual procurement | `capture_procurements.received_at` | Committed PRC |

The three Farmer dates are declarations, not independently verified field observations. The PRC harvest date is kept separate. Historical milestone revisions are append-only; the latest revision of each kind appears in the calendar. The view warns when a later Farmer declaration disagrees with an existing PRC.

## API

- `GET /api/crop-calendar/plot-seasons/{id}` returns the latest milestones, chronological events, status and discrepancies. Access is scoped to the assigned Farmer or the customer's Purchasing Staff/Customer Manager.
- `POST /api/crop-calendar/plot-seasons/{id}/milestones` takes `{ "kind": "HARVEST_REPORTED", "date": "2026-12-17", "expectedRevision": 0, "evidenceRef": "field notebook" }`. Farmer may record `SOWN`, `PLANNED_HARVEST` or `HARVEST_REPORTED`. Purchasing Staff may record `PLANNED_PROCUREMENT`. A changed revision returns 412.

When the Farmer has reported actual harvest, a new preharvest review must screen that date. Changing that reported date invalidates the review fingerprint. A new PRC line must use the same harvest date; a mismatch returns `FARMER_HARVEST_DATE_DIFFERS`. This does not retrospectively rewrite existing PRCs.

Migration `20261218101000_CaptureCropCalendar` creates `capture_crop_milestones` and permits a PRC line to record an actual harvest date without a preharvest review. A selected review still requires the date. Apply it with the matching backend and runtime grants before using the new endpoints. The migration is not a seed and does not backfill Farmer dates.
