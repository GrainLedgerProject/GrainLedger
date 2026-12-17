# Capture: plot-season market context

## Purpose

The target market is an optional cultivation/intake context. It does not set a blend ratio, replace an export order's destination, or establish residue compliance. A pesticide declaration records reported practice, not a measured concentration.

## Plot-season writes and reads

Existing POST `/api/plot-seasons` retains `payloadSchemaVersion: 1`. Its payload accepts optional `targetMarketId` (catalog UUID or null) and `commitmentNote` (at most 2,000 characters). Whitespace is trimmed and an empty note becomes null.

Create/list/detail responses include `targetMarketId`, `commitmentNote`, `targetMarketCode`, and `targetMarketName`. Old rows have no context; they are not backfilled from current orders or catalog guesses.

PUT `/api/plot-seasons/{id}` retains the required `plotId`, `seasonId`, `riceVarietyId`, and `expectedVersion`. Omitting either context field preserves its stored value. Explicit JSON null clears it. Invalid values return validation errors; an unknown catalog market returns `TARGET_MARKET_NOT_AVAILABLE`.

Existing creator/company authorization, optimistic concurrency, and in-use restrictions still apply. Context cannot be changed after the plot-season is used by procurement, a spray declaration, an active Farmer assignment, or an assignment with submission history. The legacy variety-reselection exception does not permit context changes.

Create requests without meaningful context retain the former canonical hash. Replaying a previously applied operation returns the original result; changing context under the same operation ID returns `OPERATION_CONFLICT`.

## Market options

GET `/api/plot-seasons/market-options` returns `{ "items": [{ "id": "...", "code": "...", "name": "..." }] }`. It requires an authorized customer-company actor with `farms.read` or `farms.write`. It grants no catalog-management or MRL-management permission.

## Reference-only spray advisory

POST `/api/plot-seasons/{id}/spray-advisory-preview` accepts `{ "substanceIds": [] }`; up to 100 known catalog substance IDs are allowed. Duplicates are removed. An empty list can retrieve the context/reference state without identifying a substance. Authentication, company authorization, and mutation antiforgery requirements apply even though this endpoint does not persist a decision.

The server resolves market from the plot-season, the active PADDY commodity from Catalogs, and the evaluation time from its clock. It never uses RICE limits as a substitute for a missing PADDY table. Only a published version effective at that instant is eligible.

Top-level statuses:

- `NO_TARGET_MARKET`
- `COMMODITY_NOT_AVAILABLE`
- `MRL_NOT_AVAILABLE`
- `MRL_AMBIGUOUS`
- `AVAILABLE`

Every response has `advisoryKind: "REFERENCE_ONLY"`. `AVAILABLE` means a reference table was found, not that a pesticide application, source lot, or shipment is safe or compliant. Items contain `substanceId`, decimal-string `limitValue`, `unit`, and `AVAILABLE` or `LIMIT_NOT_AVAILABLE`. Missing limits are null, never zero defaults. Version ID, version number, effective interval, source reference, and evaluation time identify the reference used.

The endpoint does not save evidence, approve a report, create a HOLD, or block saving an otherwise valid declaration. Product names without an identified substance cannot be evaluated as if their composition were known.

## Receipt/source snapshots

New procurement line responses and their immutable event snapshots include `plotSeasonContext`: target market ID/code/name and commitment note captured when procurement was registered. Source-lot detail and `SourceProvenanceReader` read this snapshot; they do not replace it with live plot-season/catalog values. Historical receipts without the field remain readable with null context.

This change does not alter mass, expected-vs-received quantities, receiving decisions, lot IDs/codes, sample links, stock, or previously recorded events. Existing declaration-list/detail APIs remain the source of authorized spray history. No new role is granted access to all historical declarations by this feature.
