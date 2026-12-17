# Preharvest screening before procurement

The first implemented gate is a **documented staff review** of reported field use before a paddy PRC is registered. Its favorable result is `ELIGIBLE_FOR_SAMPLING`: the source can be registered conditionally and a sample can then be linked to it. This is neither a measured MRL result nor permission to load an export order. Mill arrival and Export residue assessment keep their existing separate decisions.

## Current flow

1. Farmer reports an application with treated area and product amount/unit, optionally the active substance and label concentration. Purchasing Staff reviews and accepts the submission; these details are copied to the official spray declaration. Staff can also record a declaration directly.
2. Purchasing Staff chooses a plot-season, intended market, dated harvest, and evidence reference in **Paddy intake → Field screening before purchase**. The reviewer records whether the application history, product-use conditions, and buyer requirements have been checked. A confirmed absence of spraying is required when no spray record exists. A disqualifying conflict yields `INELIGIBLE`; incomplete or pending information yields `REVIEW_REQUIRED`.
3. The backend snapshots the official spray history and Farmer submission states. It does not return `ELIGIBLE_FOR_SAMPLING` when a recorded spray lacks an identified substance, product amount/unit, or treated area, when Farmer submissions are pending, or when an application date is after the harvest date. This is a completeness check, not automatic validation of a product label or an MRL.
4. Customer Manager can enable **Farmers → Preharvest purchase screening → Require review for PRC** for their company. The policy starts disabled to preserve existing registrations. When enabled, each new PRC line requires a favorable review for the same plot-season and harvest date. The backend rejects an old review if the spray or Farmer submission history changed. Exact request replay remains idempotent.
5. The immutable PRC line stores `preharvest_review_id` and `harvested_on`. The receipt and source-lot views show the historical link. A sample continues to link to the source lot; its lab result and Export assessment remain independent evidence.

The review API is `GET/POST /api/preharvest/reviews?plotSeasonId=...`; policy API is `GET/PUT /api/preharvest/policy`. Purchasing Staff and Customer Manager can read and create reviews. Only Customer Manager can change the company policy. A review includes a named actor, timestamp, evidence reference, reason, status, market, harvest date, and frozen input fingerprint. PRC errors include `PREHARVEST_REVIEW_REQUIRED` and `PREHARVEST_REVIEW_STALE`.

## Current limits

The checkboxes are a **reviewer attestation**. The system does not yet have an approved product-to-substance catalog, cultivation-use rules, label waiting intervals, or versioned buyer commitments to verify the attestation automatically. The plot-season market is provisional; the review explicitly records its own intended market, while the export order market controls the final Export assessment. A missing reviewed rule must be resolved by the reviewer; entering an application quantity cannot predict residue concentration. Do not describe the favorable status as “MRL passed.” The remaining catalog and automatic checks are tracked in [the implementation plan](../plans/capture-spray-market-risk-plan.md).

Two migrations add the review/policy tables and the optional PRC-line foreign key. Tests use an isolated PostgreSQL Testcontainer. Applying migrations to a shared database is a separate deployment step.
