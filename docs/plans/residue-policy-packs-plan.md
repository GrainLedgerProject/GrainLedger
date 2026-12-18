# Composable Residue Policy System — Implementation Plan (Hard Cutover)

Status: planned, 2026-12-17 (post-Capture `#35`, commit `6f4500e`).

This plan covers **Backend (`GrainLedger/backend`)**, **Legacy UI (`GrainLedger/apps/web`)**, and a **Frontend Handoff Spec** (`GrainLedger/docs/plans/residue-policy-frontend-handoff.md`). No edits will be made to `GrainLedger-Frontend`.

---

## 1. Pre-Plan Recheck & Baseline Verification (Post-Capture `#35`)

### Capture `#35` Impact Assessment (`6f4500e`)
- **Added 12 tables across 10 migrations** (`20261214010000`–`20261217080747`) covering farmer onboarding/declarations (`capture_farmer_*`), procurement actual costs (`capture_procurement_cost_*`), plot-season market context, and preharvest screening (`capture_preharvest_policies`, `capture_preharvest_reviews`, `capture_preharvest_use_rules`), plus `Roles.Farmer` (`OrganizationKind = null`).
- **Clean domain boundary:** Preharvest screening (`ELIGIBLE_FOR_SAMPLING` / `REVIEW_REQUIRED` / `INELIGIBLE`) evaluates reported field sprays before PRC registration and does **not** calculate residue bounds or waive Export's `SOURCE_LAB_REQUIRED` gate (`backend/src/GrainLedger.Api/Features/Capture/Preharvest/PreharvestEndpoints.cs`, [capture-spray-market-risk-plan.md](capture-spray-market-risk-plan.md)).
- **Shared lock & authorization intact:** `PreharvestEndpoints` uses `pg_advisory_xact_lock(714928352)`. `Roles.Farmer` is rejected (`403 Forbid`) by `ResidueReview.ReadScopeAsync` and `ResidueReview.AuthorizeAsync` (`backend/src/GrainLedger.Api/Features/Catalogs/ResidueRules/ResidueRules.cs`). All 12 new tables are registered in `backend/src/GrainLedger.Api/Features/Ledger/LedgerDatabase.cs`.
- **Active Capture ↔ Residue coupling points to preserve:**
  1. `LabReportEndpoints.cs` calls `residueBinder.BindConfirmedReportAsync(...)` inside the confirmation transaction (`ResidueReportReview.cs`).
  2. `ResidueEvidenceEndpoints.cs` and `WholeFlowResidueProfiles.sql` validate `ProfileCode`, `ProfileRuleId`, `ProfileSettingId`, and `LaboratoryMethod` inside `SECURITY DEFINER` SQL functions.
  3. `LabResult.Method` (`LabReport.cs`) is currently free-text and will transition to validation against the Controlled Analytical Method Catalog.

### Baseline Checks Run Before Planning
| Target | Check | Result |
| --- | --- | --- |
| `GrainLedger` backend | `dotnet build GrainLedger.slnx --no-restore` | **0 errors**, 6 warnings (`LedgerDevelopmentSeed.cs:47 CS8602`, `LedgerService.cs:27 CS9113`, 4 xUnit analyzer warnings in test files) |
| `GrainLedger` residue unit tests | `dotnet test GrainLedger.slnx --no-build --filter "FullyQualifiedName~ResidueCalculatorTests\|FullyQualifiedName~ResidueConcentrationTests"` | **44/44 passed** |
| `GrainLedger` DB integration tests | `dotnet test GrainLedger.slnx --no-build --filter "FullyQualifiedName~PreharvestReviewTests"` | Blocked in sandbox (`DockerUnavailableException` on `unix:///var/run/docker.sock`) — must run where Docker is available |
| `GrainLedger/apps/web` | `npm run build` & `npm test -- --run` | **0 errors**; **45/45 test files (293/293 tests) passed** |
| `GrainLedger-Frontend/web/grainledger` | `npm run build` & `npm test -- --run` | **0 build errors**; **50/50 test files (341/341 tests) passed** |
| `GrainLedger-Frontend/web/grainledger` | `npm run lint` | **5 pre-existing ESLint errors** (`AppSidebar.tsx:171`, `BlendPlanRequestPage.tsx:38,44,750`, `BlendPlanReviewPage.tsx:47`) + repo is at Dec 7 (`4995e3e`) without Capture `#35` UI |

---

## 2. Locked-In Architectural Decisions

1. **Scope:** `GrainLedger/backend` + `GrainLedger/apps/web` only. Generate a change specification document (`docs/plans/residue-policy-frontend-handoff.md`) for `GrainLedger-Frontend` without modifying that repository.
2. **Hard Cutover:** Clean hard replacement (database will be reset later). Remove `/api/residue-rules` and `/api/residue-policy-settings` endpoints and drop/replace old Schema-2 rule, setting, and retirement tables in the forward migration.
3. **Pack-Level Governance:** Formal review metadata (`evidenceRef`, `applicabilityStatement`, `reviewedBy`, `reviewAuthority`, `reviewedAt`, `effectiveFrom`, `effectiveTo`, `asReceivedConfirmed`) lives on **Commodity Policy Packs**, **Company Pack Adoptions**, and **Company Factor Overrides**. Building blocks (Mass Defaults, Analytical Methods / Method Policies, System Substance Factors) use lightweight metadata (`effectiveFrom`, optional `evidenceRef`/`note`, server-recorded `publishedBy`/`publishedAt`).
4. **Step Semantics:** Keep `STEP_CONCENTRATION` + `UNCONDITIONAL` as the default in the 5-factor matrix UI, while retaining optional `CUMULATIVE_CONCENTRATION` (`anchorStage`) and custom `conditions` in the backend/calculator.
5. **Capture Integration:** Enforce the Controlled Analytical Method Catalog on new lab results (`capture_lab_results.method`); retain `POST /api/residue-source-groups` re-bound to `PackAdoptionId` / `PackVersionId` / `PackCode`.
6. **Company Override Scope:** Customer Managers perform 1-click Pack Adoption / Upgrade + optional per-substance Processing Factor Overrides (including optional per-substance mass-step override). Administrators own Analytical Methods, Method Policies, Mass-Conservation Defaults, System Substance Factors, and System Commodity Packs.

---

## 3. Implementation Phases

### Phase 1 — Database Schema, Hard-Cutover Migration & Runtime Grants
Create a new forward EF migration + embedded SQL script `backend/src/GrainLedger.Api/Data/Sql/ResiduePolicyPacks.sql` (never edit historical migrations).

1. **Drop legacy Schema-2 policy objects (hard cutover):**
   - Drop triggers, functions, and tables for `catalog_residue_rule_retirements`, `catalog_residue_policy_setting_versions`, and `catalog_residue_rule_versions` (plus `catalog_publish_residue_rule`, `catalog_publish_residue_policy_setting`, `catalog_retire_residue_rule`, `catalog_residue_retirement_guard`).
   - Update `capture_residue_report_selections` and `capture_residue_source_group_versions` validators for Schema 3 (Pack-backed bindings).
2. **Create Composable Policy Pack tables (append-only/immutable via triggers except `catalog_analytical_methods.is_active`):**
   - **Layer 1 — `catalog_residue_mass_default_versions`:**
     - `id uuid PK`, `commodity_id uuid FK`, `version_no int`, `supersedes_id uuid?`, `effective_from timestamptz`, `effective_to timestamptz?`, `published_by uuid`, `published_at timestamptz`, `payload jsonb` (defines `BLENDING`, `BAGGING`, `MERGE`, `CUSTODY_INGRESS`, `CUSTODY_WITHDRAW` with `factorLower`/`factorUpper` = `"1"`, explicit `homogeneousMixing`, `conditions`, optional `evidenceRef`/`note`).
   - **Layer 2 — `catalog_analytical_methods` & `catalog_residue_method_policy_versions`:**
     - `catalog_analytical_methods`: `id uuid PK`, `code text UNIQUE` (e.g. `LC-MS/MS`, `GC-MS/MS`), `display_name text`, `is_active bool`, `created_by uuid`, `created_at timestamptz`.
     - `catalog_residue_method_policy_versions`: `id uuid PK`, `method_id uuid FK`, `version_no int`, `supersedes_id uuid?`, `effective_from timestamptz`, `effective_to timestamptz?`, `published_by uuid`, `published_at timestamptz`, `payload jsonb` (`numericInterpretationKind`, `relativeUncertaintyPercent`, `relativeUncertaintyAtZero`, `belowLimit`, `ndThresholdKind`, optional `evidenceRef`/`note`).
   - **Layer 3 — `catalog_residue_factor_versions`:**
     - `id uuid PK`, `company_id uuid?` (`NULL` = system, non-null = company override), `commodity_id uuid FK`, `substance_id uuid FK`, `version_no int`, `supersedes_id uuid?`, `effective_from timestamptz`, `effective_to timestamptz?`, `published_by uuid`, `published_at timestamptz`, `payload jsonb`:
       - `residueDefinition`, `unit = 'mg/kg'`, `decimalPlaces (0..18)`, `asReceivedConfirmed`.
       - `steps[]` (chemical steps: `DRYING`, `MILLING` × `HEAD_RICE`/`BROKEN_RICE`/`BRAN`/`HUSK`, defaulting to `STEP_CONCENTRATION` + `UNCONDITIONAL`, with optional `CUMULATIVE_CONCENTRATION` + `anchorStage` and custom `conditions`).
       - `massOverrides[]` (optional per-substance override for `BLENDING`/`BAGGING`/`MERGE`/`CUSTODY_*`).
       - Formal review metadata required when `company_id IS NOT NULL` (Company Override); lightweight note/`evidenceRef` when `company_id IS NULL`.
   - **Layer 4 — `catalog_residue_pack_versions` & `catalog_residue_pack_adoptions`:**
     - `catalog_residue_pack_versions`: `id uuid PK`, `code text` (e.g. `PADDY_RICE_STANDARD`), `commodity_id uuid FK`, `version_no int`, `supersedes_id uuid?`, `mass_default_version_id uuid FK`, `method_policy_version_ids uuid[]`, `factor_version_ids uuid[]`, `effective_from timestamptz`, `effective_to timestamptz?`, `published_by uuid`, `published_at timestamptz`, `payload jsonb` (single full review envelope + `asReceivedConfirmed`).
     - `catalog_residue_pack_adoptions`: `id uuid PK`, `company_id uuid FK`, `pack_code text`, `pack_version_id uuid FK`, `version_no int`, `supersedes_id uuid?`, `override_factor_version_ids uuid[]`, `effective_from timestamptz`, `effective_to timestamptz?`, `published_by uuid`, `published_at timestamptz`, `payload jsonb` (single company review envelope).
     - Guard: every `override_factor_version_id` must belong to `company_id`, match the pack's `commodity_id`, and have unique `substance_id`.
   - **Protected SQL publishers** (all under `pg_advisory_xact_lock(714928352)`, `SECURITY DEFINER`, `REVOKE ALL ... FROM PUBLIC`):
     - `catalog_publish_residue_mass_default`, `catalog_publish_residue_method_policy`, `catalog_publish_residue_factor`, `catalog_publish_residue_pack`, `catalog_publish_residue_pack_adoption`, plus method catalog create/status toggle functions.
3. **Runtime grants (`backend/src/GrainLedger.Api/Features/Ledger/LedgerDatabase.cs`):**
   - Replace removed Schema-2 grants/checks with the new Residue Policy Pack tables (`SELECT`) and `EXECUTE` on the new `catalog_publish_*` / method catalog functions.

---

### Phase 2 — Backend Catalog APIs (`Features/Catalogs/ResidueRules/`)
Replace `ResidueRules.cs` and `ResiduePolicySettings.cs` (and update `CatalogModule.cs`) with the new composable policy endpoints preserving `ResidueReview.AuthorizeAsync` / `ReadScopeAsync` (`Administrator` = `residue.policy.manage`, `CustomerManager` = `residue.company-policy.manage`, `Farmer` = `403`):

- `GET/POST /api/analytical-methods` & `PATCH /api/analytical-methods/{id:guid}/status` (Admin manages; Capture/Customer/Mill read active methods).
- `GET/POST /api/residue-method-policies` (Admin publishes immutable method interpretation versions).
- `GET/POST /api/residue-mass-defaults` (Admin publishes immutable commodity mass-conservation defaults).
- `GET/POST /api/residue-substance-factors` (Admin publishes system 5-factor rows; CustomerManager publishes own-company single-substance overrides).
- `GET/POST /api/residue-packs` & `GET /api/residue-packs/{id:guid}` (Admin publishes Commodity Policy Packs pinning Layers 1–3; `GET` returns resolved member details).
- `GET/POST /api/residue-pack-adoptions` & `GET /api/residue-pack-adoptions/{id:guid}` (CustomerManager adopts/upgrades a pack in 1 click, optionally attaching company factor overrides; supports idempotent replay by `Id`).

---

### Phase 3 — Resolver, Calculator, Capture Binding, Export & F12 Propagation
1. **Policy Reader & Compiler (`ResiduePolicyReader` + `ResidueEvidenceResolver.cs`):**
   - Extend `ResiduePolicyReader.ReadAsync(companyId, substanceIds, snapshotAt)` to load the company's effective `catalog_residue_pack_adoptions` + pinned `pack_version`, `mass_default_version`, `method_policy_versions`, system `factor_versions`, and company `override_factor_versions`.
   - Compile each `(company, commodity, substance, at)` into resolved laboratory method policies and step factors:
     - **Lab policy:** looked up by controlled method code from the pack's pinned `method_policy_versions` (missing/disabled method or unsupported result kind → `UNRESOLVED`).
     - **Chemical steps (`DRYING`, `MILLING`):** Company Override → System Factor → `null` (`UNRESOLVED`, never guessed `1`).
     - **Mass-conservation steps (`BLENDING`, `BAGGING`, `MERGE`, `CUSTODY_INGRESS`, `CUSTODY_WITHDRAW`):** Company Override `massOverrides` → System Factor `massOverrides` → Pack `massDefaults` → `null` (`UNRESOLVED`).
     - **Provenance & `ProfileCode`:** Emit deterministic `ProfileCode` (`PACK:{packCode}:{substanceId}`) and granular `ResidueRuleReference` component keys (`pack`, `adoption`, `mass-default`, `method-policy`, `factor`, `override`), keeping `ResidueCalculator.cs`, `AssessedMilpSearch.cs`, and `ExportResiduePropagation.cs` exact rational arithmetic and MILP grouping intact with zero math regression.
2. **Capture Lab Reports & Evidence Binding:**
   - `Features/Capture/LabReports/LabReportEndpoints.cs`: Enforce on draft creation/update that every non-null `LabResult.Method` matches an **active `code`** in `catalog_analytical_methods` (`400` validation problem otherwise; trims/normalizes against canonical catalog code). Leave Capture `#35` Preharvest screening untouched.
   - `Features/Ledger/Residue/ResidueReportReview.cs`, `Features/Capture/ResidueEvidence/ResidueEvidenceEndpoints.cs`, and SQL `capture_publish_residue_selection` / `capture_publish_residue_source_group`:
     - Update to Schema `3` bindings referencing `PackCode`, `PackVersionId`, `PackAdoptionId`, `MethodPolicyVersionId`, `FactorVersionId` (removing `ProfileRuleId` / `ProfileSettingId` references to dropped Schema-2 tables).
     - Preserve single-action automatic binding on Lab Report confirmation (`BindConfirmedReportAsync`) and source-group fallback (`POST /api/residue-source-groups`) re-bound to `PackAdoptionId`.
3. **F12 Change Propagation & Risk Reads (`ResidueChangePublication.sql`, `ResiduePropagation.sql`, `ResidueRiskEndpoints.cs`):**
   - Update `ledger_residue_changes.cause_kind` constraint to include `PACK_PUBLISHED` and `PACK_ADOPTED` (replacing `PROFILE_PUBLISHED` / `PROFILE_RETIRED` / `POLICY_ADOPTION` triggers on dropped tables).
   - Attach `AFTER INSERT` triggers on `catalog_residue_pack_versions` and `catalog_residue_pack_adoptions` calling `ledger_residue_publication_journal()` under lock `714928352`.
   - Update `ledger_residue_job('DISCOVER')` and `ledger_residue_public_risk` to resolve substances and affected company lots from `catalog_residue_pack_adoptions` + `catalog_residue_pack_versions`.

---

### Phase 4 — Legacy UI (`GrainLedger/apps/web`)
Update only `GrainLedger/apps/web/src/` (no edits to `GrainLedger-Frontend`):
- **`ResidueRuleMaintenance.tsx` & `residueProfiles.ts`:** Replace the monolithic 12-row form with a 4-tab Admin workspace:
  1. *Mass-Conservation Defaults* (1 form per commodity).
  2. *Analytical Methods & Lab Policies* (create/toggle methods + define uncertainty/`<limit`/`ND` once per method).
  3. *Processing Factors Matrix* (substances × 5 factors: Drying + 4 Milling fractions, scalar or `[low, high]`, plus optional advanced drawer for `CUMULATIVE` / custom `conditions` / per-substance mass overrides).
  4. *Commodity Policy Packs* (select Mass Default + Method Policies + Substance Factors, publish `v1 → v2` under one review envelope).
- **`CompanyResiduePolicies.tsx`:** Replace per-series adoption controls with **1-click Adopt / Upgrade Commodity Pack** + inline **Company Factor Override** editor on individual `(substance, step)` cells without cloning the pack.
- **`LabReports.tsx`:** Load `/api/analytical-methods` and render a controlled method `<select>` dropdown on lab result rows.
- **`ResidueEvidenceControls.tsx`:** Update source-group and report-selection binding payloads to Schema 3 (`packCode`, `packVersionId`, `packAdoptionId`).
- Update corresponding Vitest suites (`ResidueRuleMaintenance.test.tsx`, `CompanyResiduePolicies.test.tsx`, `LabReports.test.tsx`, `ResidueEvidenceControls.test.tsx`, `residueProfiles.test.ts`).

---

### Phase 5 — Frontend Handoff Spec (`GrainLedger/docs/plans/residue-policy-frontend-handoff.md`)
Write a dedicated change specification for `GrainLedger-Frontend` (without editing that repo) covering:
- **Removed endpoints:** `/api/residue-rules*`, `/api/residue-policy-settings*`.
- **New endpoints & exact JSON TypeScript interfaces:** `/api/analytical-methods`, `/api/residue-method-policies`, `/api/residue-mass-defaults`, `/api/residue-substance-factors`, `/api/residue-packs`, `/api/residue-pack-adoptions`.
- **Breaking payload changes:** Schema-3 `ResidueReportSelection` / `ResidueSourceGroupVersion`, strict `LabResult.Method` catalog validation, and updated `ResidueRiskEvent` cause kinds (`PACK_PUBLISHED`, `PACK_ADOPTED`).
- **Exact `GrainLedger-Frontend` files to update:** `src/api/residue.ts`, `ResidueProfilesPage.tsx`, `ResidueProfileEditor.tsx`, `CompanyResiduePoliciesPage.tsx`, `LabSampleRegistrationPage.tsx`, `ResidueEvidencePage.tsx`, `ResidueRiskPage.tsx`, plus fixing the 5 pre-existing ESLint errors (`AppSidebar.tsx`, `BlendPlanRequestPage.tsx`, `BlendPlanReviewPage.tsx`).

---

### Phase 6 — Tests & Verification
1. **Backend (isolated Testcontainers PostgreSQL — never shared Supabase):**
   - Migrate residue integration tests (`ResidueScenario.cs`, `ResidueCompanyPolicyTests.cs`, `ResidueEvaluationTests.cs`, `ResidueReportReviewTests.cs`, `ResiduePropagationTests.cs`, `ResidueExportPropagationTests.cs`, `ResidueRiskApiTests.cs`, `ResidueMatrixTests.cs`, `ResidueGroupBoundaryTests.cs`, `ExportAcceptanceTests.cs`) to the Composable Policy Pack API + add `ResiduePolicyPackTests.cs` covering:
     - 1-click pack adoption, exact outward-rounded parity bounds, fail-closed missing factor / disabled mass default / unregistered method, single-cell company override + pack `v2` pinning & upgrade, immutable audit snapshots, `CUMULATIVE` + custom `conditions` opt-in, strict lab method catalog enforcement, `Farmer` role `403`, and F12 propagation to Export plans/containers.
   - Run `dotnet build GrainLedger.slnx`, pure unit tests (`ResidueCalculatorTests`, `ResidueConcentrationTests`), and full Docker Testcontainers integration suites (`Residue*`, `PreharvestReviewTests`, `Export*`, `PermissionContractTests`).
2. **Legacy UI (`GrainLedger/apps/web`):**
   - Run `npm test -- --run` and `npm run build` (0 errors).
3. **Live local API/browser smoke (against disposable DB):**
   - Admin publishes Mass Defaults + `LC-MS/MS` Method Policy + Processing Factors + Pack `v1` → Customer Manager adopts Pack `v1` in 1 click → Capture confirms lab report using `LC-MS/MS` dropdown (auto-binds) → Ledger lot preview & locked snapshot return `COMPLETE` bounds → F12 worker propagates on Pack `v2` upgrade while locked `v1` snapshot stays immutable.
