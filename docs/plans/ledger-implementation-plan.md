# Ledger implementation and verification

Status: Core ledger workflows and mixed-bulk storage implemented locally; mixed-bulk isolated verification completed on 2026-10-20. Final build passed, backend suite passed 330 tests, web suite passed 112 tests, and production frontend build passed. Authenticated HTTP/browser evidence and remaining fail-closed policy boundaries are recorded in [mixed-bulk storage plan](mixed-bulk-storage-plan.md). This is not a deployment/production-readiness claim. Shared-database migrations, seeds and schema/role/grant changes require explicit database-owner approval.

## 1. Scope and sources

Implemented baseline follows source documents listed below. Source diagrams inform business semantics; schema, transaction, immutable payload and locking are engineering decisions, not claims source diagrams mandate those mechanisms.

Confirmed decisions:
- Deliver usable ledger with real prerequisites and basic working UI.
- Adopt qualified stage matrix as implementation baseline, not factory approval.
- Receiving loss uses a default 2% threshold with optional company overrides; configuration changes require authorized Administrator and append-only history.
- One procurement represents one complete arrival; use separate procurement per load. No truck model, partial arrivals, customer settlement or surplus acceptance.
- Give Mill Operators task-scoped reads in assigned facilities, never customer-wide access.
- Fail closed where approved business rules or API contracts are absent.
- Preserve accepted deferred reservation-correction contract: correction `RELEASE` requires correction correlation but no movement linkage; only `CONSUME` and `REVERSE_CONSUME` require movement linkage. Reservation implementation remains excluded from this milestone.

Sources in `/home/asemika/Documents/ObsidianVault/MyVault/captone/`:
- `docs/GrainLedger_V2.pdf`, pp. 3–9: balance, immutable history, ownership, F08–F10.
- `diagrams/erd_v2/rev_3/BUSINESS_RULES.md`: transaction, lineage, correction and HOLD semantics.
- `diagrams/dbdiagram/rev_1/grainledger.dbml`, `REVIEW.md`: PostgreSQL mapping and mapping discrepancies.
- `diagrams/usecase/rev_3/plantuml/NOTES.md`: actor responsibilities/workflow boundaries.

These source revisions were inspected. Diagram design is not proof of factory/supervisor approval. Physical schema is mapping reference, not instruction to replace Identity implementation.

### Included

- Facilities, locations, equipment, commodities, occupancy/clearance, staff assignments, evidence-backed policy and compatibility setup.
- Catalog-backed farmer, plot, season, procurement and source-lot creation; processing, transfer, mass balance and lineage.
- HOLD handling, notifications, immutable evidence, and processing corrections.
- Scoped stock, composition, history and operational UI.

### Separate milestones

- Mixed-bulk location pooling and custody accounting are implemented locally. Eligibility is explicit and evidence-backed; see [mixed-bulk storage plan](mixed-bulk-storage-plan.md). Sampling/lab workflow and [residue bounds](residue-bounds-plan.md#9-delivered-residue-bounds-contracts) are separate implemented modules/features. Market compliance, export orders, reservation, loading/container traceability, and genuine transport shortage/gain settlement remain excluded.

## 2. Architecture and database boundary

See `docs/architecture.md` for module structure, role provisioning, UI workflow map, runtime/migration deployment steps, exact numeric and lineage guarantees, and explicit exclusions.

- Identity, Catalog, Capture and Ledger are host modules with owned schemas/migrations. No EF entities cross module boundaries. Official Capture procurement is integrated with Ledger; retired MockCapture modules, routes and `--seed-mock` remain unavailable. Development-only `--seed-ledger` creates clearly labeled demo mill setup and stock through the official Catalog/Capture/Ledger APIs; see [development accounts](../guides/development-accounts.md).
- Capture procurement and Ledger lot/posting/package writes share one PostgreSQL transaction; module routines never commit caller transaction.
- Migration order is Identity → Catalog → Capture → Ledger. Preserve generated migration history and historical Ledger data. No automatic conversion of legacy synthetic records. Migration/seed on shared database requires explicit owner approval.
- Runtime login is pre-created, restricted and non-owner; ordinary startup never migrates. Never use postgres superuser as runtime or point Development migration at production/a teammate database.
- Ledger mutation goes through finite protected PostgreSQL commands; runtime cannot directly mutate Ledger tables/projections. Protected routines enforce persisted actor checks and accounting invariants.
- Source/stock writes acquire advisory lock `714928352` before source/stock rows; `READ COMMITTED` required. One global lock intentionally serializes operations.
- No broker, separate service, generic workflow engine or frontend framework.

## 3. Implemented workflow contracts

### Setup and permissions

Setup configures facilities, locations, equipment, commodities, staff assignments, compartment occupancy/clearance, evidence-backed effective tolerance policies and blend compatibility. Customer/staff safe lookups expose only needed non-sensitive IDs/names. Authorization checks persisted actor, permission, owner and facility; UI gating is not security.

The setup screen follows dependencies: **Catalog basics → Facilities → Locations, equipment and staff → Evidence-backed policies and compatibility**. **Everyday maintenance** groups compartment clearance and receiving thresholds separately from initial provisioning. Equipment inventory shows the facility for each record, including in read-only scoped views; the selected **Facility for setup** is shared by location/equipment creation and staff assignment.

Administrator manages platform/accounts, but has no inherited processing, variance approval, processing correction, HOLD response or other business authority. Mill Manager and Mill Operator require explicit permission and assigned facility. Operator data excludes farmer contacts and unrelated sensitive source/evidence fields. Purchasing Staff owns own-company Capture farmer and procurement data.

Basic setup records support scoped, version-checked edits by their current creator; unknown legacy creators remain read-only. Name edits are allowed while referenced; removal of in-use facilities, locations or equipment returns conflict. Deletes are soft deletes, not erasure: persisted rows/history remain, active lists/details/selectors/counts hide tombstones, IDs/codes stay reserved, and restore is unsupported. Capture farmer/plot/season/plot-season edits and deletes are limited to unused records owned by the current actor; procurement, source, evidence, history and committed stock remain immutable.

Equipment has a separate **Retire** action for historical references. `POST /api/ledger/equipment/{id}/retire` requires `{ "version": "<current UUID>" }`, cookie CSRF where applicable, persisted `platform.configure`/Administrator authority and the current creator. Success returns `200 { "id": "<UUID>" }`; the row becomes unavailable through the existing `is_deleted` lifecycle without deleting or rewriting operations, reviews, corrections or postings. Stale versions, already removed equipment, active drafts and pending corrections return `409`; resolve pending work first. New drafts and commits cannot use retired equipment. `DELETE /api/ledger/equipment/{id}` remains unused-only; setup `canDelete` is reference-aware and `canRetire` reports referenced equipment eligible for retirement. Both actions serialize with operational writes under the existing `READ COMMITTED` advisory lock.

Historical operation summaries/details and chronological/lot-history views display retired equipment as **Name (retired)**. This is current display metadata, not a rename: the stored equipment name, operation content and event details remain unchanged. Active equipment names have no suffix, and retired equipment stays absent from new-use selectors.

This lifecycle requires forward Ledger migration `20261023000000_RetireEquipment` and matching runtime-role validation/grants. It is not installed by normal startup. Approval for this change covers disposable PostgreSQL verification only, not shared Supabase deployment.

Catalog and Capture lists and large Ledger queues use bounded server-side search/filter/sort/pagination, with supported filters scoped and sort fields allowlisted. Their paged responses include `items`, `page`, `pageSize`, `totalCount`, `hasMore`; page size defaults to 25 and caps at 100. Basic Ledger setup endpoints return small arrays that the UI filters, sorts and pages locally. Selectors use bounded searchable lists and may include only authorized pinned selections. Pager displays `<< < 1 2 3 > >>` with up to five numeric page links and accessible first/previous/next/last names. Catalog mutations require current ETag (`If-Match`); Capture edits require `expectedVersion`, deletes send version. Operation drafts and replacement operation drafts are editable with matching version; correction requests, committed operations/postings and dependent history are immutable.

### Receipt and receiving

Procurement contract uses `POST /api/procurements` for source registration, `GET /api/ledger/receiving-tasks?facilityId={id}&page=1&pageSize=25` and `GET /api/ledger/receiving/{id}` for assigned-facility task/detail, and `POST /api/ledger/receiving/{id}/measurements` and `/reviews` for operator arrival and manager decisions. Exact DTO fields, status names, and migration marker are in [procurement API](../api/procurement-api.md).

- One procurement is one complete arrival, with separate procurement per load and no truck model. Operator submits a complete actual-mass set for every line. Exact normalized match confirms arrival and posts actual mass. A complete positive set with at least one shortage and every line within the snapshotted company threshold posts actual mass as `RECEIVED_WITHIN_TOLERANCE`; any surplus or over-threshold shortage remains pending review with no stock.
- Manager review requires reason and evidence scoped to procurement owner and assigned facility. `APPROVE_SHORTAGE` is valid only if every line is at or below expected and at least one is short; it posts actual mass only. `REQUEST_REMEASUREMENT` appends request/observations; `KEEP_BLOCKED` leaves unexplained shortage/surplus without stock. Surplus acceptance remains unsupported.
- Persist exact decimal strings and normalize supported catalog mass units to positive `numeric(20,6)` kg without rounding. Preserve immutable source expectation separately from actual measurements and append-only measurement/review history.
- Registration, complete measurements, manager decision and accepted stock posting use one shared transaction and Ledger advisory lock `714928352` at `READ COMMITTED`; accepted actual mass and receiving transition are atomic. `receivingVersion` begins at 0 and increments on mutation; stale version/set conflicts. Same operation ID, canonical payload and actor replays saved result; changed payload conflicts.
- Receiving thresholds: system default starts at 2%; authorized Administrators can set company overrides. Exact decimal-string, versioning, own-company privacy, immutable config-history and per-measurement applied-snapshot contracts are documented in [procurement API](../api/procurement-api.md). Threshold changes affect new measurement submissions only; do not recompute pending decisions or old snapshots.

### Operations, variance, units and lineage

- Supported: drying, milling actual fractions, merge, compatible blend, bagging preserving product identity, and unchanged-lot transfer. Stage matrix below is adopted implementation baseline, not factory approval.
- Operation draft supports full edit. Commit checks persisted ownership/permission, facility, positive inputs/outputs, stock, stage, HOLD/correction/receiving restriction, effective policy, compatibility and transfer constraints.
- Processing form derives non-blending output commodity from first input lot. Drying derives `DRIED_PADDY`; milling selects only actual supported fractions; merge inherits input stage and product identity; bagging derives `BAGGED_RICE` while retaining underlying identity. Blending retains explicit output commodity selection and approved compatibility checks. Deterministic stage/identity fields are not editable; editing an existing draft reapplies these rules without rewriting committed records.
- Exact signed `variance_kg = input − output − declared_loss`; allowed tolerance = input × confirmed percentage / 100. Missing applicable policy rejects even exactly balanced commit. No silent zero/PDF illustrative percentage.
- Nonzero variance needs manager confirmation bound to reviewed exact draft version/content and evidence; edit invalidates confirmation. Client `confirmedBy` never authorizes. Declared loss is separate from signed variance; neither variance nor loss hides byproduct stock.
- Quantities use exact decimal and `numeric(20,6)` kg. Original units/measure remain available. Invalid precision/conversion fails instead of rounding silently.
- Largest-remainder lineage uses integer micro-kg: for each output allocate across inputs, then each input share across its source contributions; UUID tie-break at each allocation; combine equal source rows. Contributions exactly sum output mass. Transfer adds no lineage.

### Mixed-bulk location pools

Local Ledger opt-in uses location `mixedBulk` (false by default) and explicit append-only policy bound to location kind, owner, commodity, stage and product identity, effective time and evidence. Supported kinds are `STORE`, `SILO`, `COMPARTMENT`; not `ISOLATION`. Policy writes use `POST /api/ledger/mixed-bulk-policies` and require `identityScopeConfirmed: true`; no policy defaults or seeds exist. Current pool generations and revisions are read from Ledger stock/setup; write inputs include `poolRevision`, and stale generations require explicit reload, reselect and draft resave.

Arrivals, eligible transfers and processing outputs entering mixed locations merge into a new generation; withdrawals allocate aliquot source shares by integer micro-kg largest remainder and UUID tie-break, with exact source-wise complement. Pool composition is not a second withdrawable balance. Procurement source expectation remains unchanged; source-attributed remaining/available stock, pool total and current lot/revision are distinct fields. Positive ancestry drives HOLD through pool and processing descendants; later source top-up does not taint earlier aliquots. Lab evidence remains tied to original source and `NOT_ASSESSED`, with no automatic stock/HOLD change.

Ambiguous multi-position residual attribution, mismatched identities, absent policy, held ingress/top-up and custody corrections fail closed. No unmix, downstream correction cascade, or correction of an untouched mixed-custody package is enabled without approved policy. Full drain retains identity until clearance. Migration `20261020000000_MixedBulkStorage` is forward-only, local implementation only; no reset/backfill/conversion and no shared deployment. Approval required before shared migrations, grants, seeds or schema changes.

### Corrections, HOLD and evidence

- Customer Manager creates own-company HOLD. Manager assigned facility can acknowledge, isolate, respond with scoped evidence; notification creation/read does not release. No HOLD release action exists.
- Operator requests processing correction; request blocks original output. Manager reconciliation evidence binds exact current physical positions and reviewed complete replacement draft version/content/output locations, including transferred positions. Commit rechecks; editing replacement invalidates reconciliation. Transfer history is preserved and explicitly compensated, not auto-unwound. Original postings remain; each reversal is unique. Downstream consumption rejects direct correction; cancellation needs evidence that original was correct.
- Independent HOLD/restrictions cannot be cleared by correction. Held original cannot be corrected as a release path; replacement retains applicable HOLD.
- Evidence bytes, committed source receipt/header/items and postings remain durable and immutable; downloads require current owner/facility scope. Official Capture does not expose arrival observations or receipt corrections.

Exact routes/DTO implementations: [Capture module](../../backend/src/GrainLedger.Api/Features/Capture), [Catalog module](../../backend/src/GrainLedger.Api/Features/Catalogs), and [Ledger module](../../backend/src/GrainLedger.Api/Features/Ledger). See [procurement API](../api/procurement-api.md). Retired `/api/capture-mock/*` routes return 404.

## 4. Stage matrix — implementation baseline

Enforced implementation baseline; not externally approved factory rules.

| Operation | Inputs | Outputs |
| --- | --- | --- |
| Receipt | Registered procurement line | RAW_PADDY |
| Drying | RAW_PADDY | DRIED_PADDY |
| Milling | DRIED_PADDY | Actual produced HEAD_RICE, BROKEN_RICE, BRAN, HUSK fractions |
| Merge | Same commodity, stage and product identity | Same commodity, stage and product identity, new lot |
| Blending | Explicitly compatible products | BLENDED_RICE |
| Bagging | Head/broken/blended rice | BAGGED_RICE preserving product identity |
| Transfer | Existing lot | Ordinary destination retains lot; mixed-bulk destination creates current successor generation |
| Compensation | Original eligible postings | Accounting reversal within atomic correction; mixed-bulk custody corrections fail closed |

Milling records positive fractions actually produced, not fabricated four outputs. Byproducts remain stock; no dispatch/disposal workflow. Rice label alone does not imply compatibility. Repeated drying, remilling, unpacking, standalone write-off, generic stock adjustment and HOLD release are undefined/unsupported and fail closed.

## 5. Verification and acceptance

Required current-suite coverage: concurrency/overspend and atomic rollback; authorization and facility scope; idempotency/conflict; policy/compatibility fail closed; variance confirmation invalidation; exact lineage rounding; transfer identity; HOLD and processing-correction races; immutable evidence/history and one-time reversal; unit precision and procurement registration without stock; exact arrival, mismatch block, shortage approval, append-only remeasurement, unresolved discrepancy, stale version/set, scoped evidence, and runtime direct-mutation denial. Integration tests use PostgreSQL/Testcontainers, not in-memory DB.

Historical synthetic workflow descriptions and earlier arrival/correction browser reports are historical only; they do not establish current receiving behavior or migration acceptance. Historical Capture rows with `receiving_workflow IS NULL` and existing Ledger stock remain grandfathered unchanged; threshold snapshots remain absent for pre-feature measurement sets.

Earlier implementation owner reported completed checks; those results remain historical:

- Initial `dotnet build GrainLedger.slnx` succeeded; earlier `dotnet test GrainLedger.slnx --no-build`: 87 passed, 0 failed.
- Earlier `npm test`: 14 passed; `npm run build` passed.
- Earlier synthetic browser and cutover reports are historical only; they do not verify current physical receiving behavior or its migration.

Receiving-threshold implementation verification (isolated PostgreSQL, real HTTP/cookie sessions):

- Backend build passed with existing NU1902/NU1903 Pkcs 10.0.0 and unread-access CS9113 warnings. Full `dotnet test GrainLedger.slnx --no-build`: 273 passed, 4 failed of 277. All 34 `Receiving*` cases passed, including migration, threshold concurrency/strict input, and inherited-column runtime denial. Three unrelated SampleTests fail because SeedSourceAsync commits event payload `{}` before procurement and provenance trigger rejects it. Identity reciprocal admin-demotion race returned 401 + 200 where existing test expects 409.
- Web `npm test`: 87 passed across 17 files; `npm run build` passed.
- Isolated browser: company A default 2%, 100 kg → 98 kg accepted with 98 kg stock; 100 kg → 97.5 kg awaited manager with zero stock. Administrator changed default 2% → 3% with append-only server actor/time/reason history and created company B 3% override. B accepted 100 kg → 97.5 kg with 97.5 kg stock and `COMPANY_OVERRIDE` revision; own-company read exposed 3% without broad Setup access. Restoring default 2% left earlier pending/accepted snapshots unchanged. Manager approved A's 97.5 kg shortage with reason and scoped evidence; actual mass posted, stored 2% snapshot and config remained unchanged.
- Setup/manager browser layout at 375 px had no body overflow; tables used local horizontal overflow; browser errors empty. No shared database migration, seed or data-changing check was performed.

Backend suite was not fully green. Shared database deployment not verified. Live Google consent, factory approval and real-stock pilot approval are not established by these checks.

Useful commands:

```bash
dotnet build GrainLedger.slnx
dotnet test GrainLedger.slnx --no-build
npm test
npm run build
```

Backend integration tests require Docker/Testcontainers. Browser test host is test-only. Live Google consent requires credentials.

## 6. Fail-closed boundaries

| Area | Implemented behavior | Requirement to broaden |
| --- | --- | --- |
| Tolerance | No confirmed effective processing policy → no processing commit, even exact balance. Synthetic values only in test/demo. | Confirmed operation percentage/effective date/evidence. |
| Compatibility | No explicit compatible input-product rule → no blend. | Approved combinations/output identity. |
| Receiving discrepancy | Exact operator match or complete within-threshold set posts measured actual; over-threshold shortage/surplus stays pending for manager; manager shortage approval posts actual only; remeasurement appends. | No customer settlement, partial arrival or surplus approval. |
| Byproduct dispatch/disposal | Outputs remain stock, no fabricated outbound posting or hiding in loss. | Approved dispatch/disposal workflow. |
| HOLD release | No release action; response/isolation/read/correction do not clear it. | Explicit authority/evidence/audit/multi-HOLD rule. |
| Receipt correction | No current correction endpoint; existing stock/source history remains unchanged. | Approved endpoint and reviewed provenance workflow. |
| Wrong owner | Reject source/owner change in this workflow. | Explicit controlled provenance workflow. |
| Reprocessing | Undefined repeated stages/actions rejected. | Explicit operation/stage/product/mass-balance rules. |

A blocked lot/action does not block unrelated eligible work. No live-stock pilot may rely on omitting unsupported physical movement from ledger.


## Correction of an output location

Migration `20261201000000_CorrectionOutputLocations` permits an evidence-reviewed replacement output to use a different active, non-isolation location in the original facility. The original owner and facility cannot change. Normal startup does not install this migration; shared deployment requires explicit approval.

The operator prepares the replacement with the original inputs and explicit `originalLotId` links for unchanged output products. The manager reconciles every current recorded position of the original outputs, uploads evidence, and reviews the exact replacement version and destination changes. The recorded positions must remain truthful; do not substitute the intended new location in `reconciliation`.

Operator package commit reverses the original postings and records the replacement atomically. It drains the old output lots, credits the replacement lots at the reviewed destinations, and leaves the original input consumed exactly once. Original events, code origins and correction history remain available. Retries cannot duplicate compensation. Existing downstream-use, HOLD, receiving, mixed-bulk, clearance, balance-policy, scope, and stale-version checks still apply.

Example: a 14,000 kg milling input produces 8,400 kg head rice, 1,400 kg broken rice, 1,120 kg bran, 2,800 kg husk and 280 kg declared loss. Correct only the broken-rice destination from the finished store to the broken-rice store. The unchanged products retain their codes through new replacement lot identities. A real movement from a correctly recorded original location uses a transfer instead.


### Finished-lot quality confirmation by mill operators

- `POST /api/ledger/planning-quality-observations` requires `blend.quality-evidence.manage`, assigned exclusively to MillOperator. CustomerManager retains assessment policy management and read access to its own observations; ExportStaff retains planning read access.
- Migration `20261201010000_MillOperatorQualityObservations` replaces the write/read functions without rewriting existing observations or changing runtime function grants. Writes require an assigned active facility, positive stock belonging to the requested owner at that facility, matching evidence and units, review metadata and sequential versions. Operator reads enforce the same facility and lot-owner scope.
- Standalone frontend: `/mill/quality-observations`, menu “Chất lượng lô thành phẩm”. Select the stock owner independently of the operator's mill organization, then facility, lot and measurement. Customer MRL policy remains at `/compliance/safety-margin`.
- Apply the migration through the owner deployment process only after explicit shared-database approval. Restart the API and refresh the session after deployment. No shared migration or business-data writes are part of implementation verification.


### Proposal display labels and saved-allocation rechecks

- Proposal GET/POST allocation rows and decision reservation lines return `locationName` alongside `locationId`. Names are current display labels, fetched in one owner-scoped query; immutable proposal snapshots, references and fingerprints remain unchanged. Decision names are joined in the existing decision/reservation snapshot query. FE renders names and retains IDs as a tooltip/fallback for older responses.
- Pending proposal read, approval and execution authorization rebind only server-stored allocation revisions to the current scoped candidate snapshot. They keep the exact lot IDs, location IDs, quantities, mode and compatibility rule, and rerun inventory, whole-kg, variety, HOLD, lineage, demand, residue, MRL, QC and yield checks. Dependency revisions must still match the original evidence. Approval retains its transaction/advisory lock and atomic reservation.
- Public preview, manual adjustment and proposing a preview still require the original current scope revision. Unrelated transfers or reservations no longer invalidate a saved proposal, while changes affecting its selected stock or evidence continue to block it.
- No database migration is required. Restart the API after deploying the new build; existing pending proposals can then be rechecked without rewriting or resubmitting them.


### F14 finding labels

- Preview responses and proposal assessment projections enrich `RESIDUE_LIMIT` findings with `substanceCode` and `substanceName`, resolved from the existing `reference` UUID. `QUALITY_LIMIT` findings similarly include `attributeCode` and `attributeName`. Both use bulk catalog reads. Unknown references retain the original finding without guessed labels.
- Enrichment occurs outside persisted preview/proposal snapshots and their fingerprints; checks, thresholds, quantities, evidence and `reference` remain unchanged. Existing saved proposals receive names when read. No migration or data backfill is needed.
- FE preview cards and proposal detail render these labels with the original finding code as a backward-compatible fallback. The existing preview `substanceNames` dictionary remains available.


### Production and loading residue product scope

- Production request, commit and output review, loading, scope review and closure use the same PADDY-derived finished-rice commodity matching as proposal assessment. A complete scoped residue result for HEAD_RICE, BROKEN_RICE or BLENDED_RICE may be assessed against a RICE order; bagging may retain that rice product identity at BAGGED_RICE stage. Raw paddy and unrelated products or commodities are not converted by this rule.
- Physical commodity IDs, product stages and source-lab evidence remain unchanged. Source coverage, required analytes, units, applicable MRL, safety margin, quality, variety, current evidence revisions, HOLDs, permissions and stock transactions still apply.
- HTTP regression tests cover native and RICE orders through production, output review, loading and closure, plus current MRL failure, source-lab retest conflict and HOLD rejection without input consumption. No database migration or shared-data update is required.
