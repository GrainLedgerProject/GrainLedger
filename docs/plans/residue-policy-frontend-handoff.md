# Composable Residue Policy System — Frontend Handoff Specification (`GrainLedger-Frontend`)

Status: ready for implementation (aligned with `GrainLedger` branch `feat/residue-policy-packs`, Schema 3 hard cutover).

**Scope note:** This document specifies all API, TypeScript contract, validation, and UI updates required in `GrainLedger-Frontend/web/grainledger`. No files in `GrainLedger-Frontend` were modified from `GrainLedger`.

---

## 1. Summary of Backend Breaking Changes

1. **Hard Cutover of Legacy Schema-2 Policy Endpoints (Removed):**
   - `GET /api/residue-rules`, `GET /api/residue-rules/{id}`, `POST /api/residue-rules`, `POST /api/residue-rules/{id}/retire` — **REMOVED** (`404`).
   - `GET /api/residue-policy-settings`, `GET /api/residue-policy-settings/{id}`, `POST /api/residue-policy-settings`, `POST /api/residue-policy-settings/batch` — **REMOVED** (`404`).
2. **New 4-Layer Composable Residue Policy Endpoints:**
   - Layer 1 (Mass-Conservation Defaults): `GET/POST /api/residue-mass-defaults`, `GET /api/residue-mass-defaults/{id}`
   - Layer 2a (Controlled Analytical Methods): `GET/POST /api/analytical-methods`, `PATCH /api/analytical-methods/{id}/status`
   - Layer 2b (Method Interpretation Policies): `GET/POST /api/residue-method-policies`, `GET /api/residue-method-policies/{id}`
   - Layer 3 (Substance Processing Factors & Company Overrides): `GET/POST /api/residue-substance-factors`, `GET /api/residue-substance-factors/{id}`
   - Layer 4a (Commodity Policy Packs): `GET/POST /api/residue-packs`, `GET /api/residue-packs/{id}` (returns resolved `massDefault`, `methodPolicies`, `factors`)
   - Layer 4b (Company Pack Adoptions): `GET/POST /api/residue-pack-adoptions`, `GET /api/residue-pack-adoptions/{id}` (returns resolved `pack` and `overrides`; idempotent replay by `id`)
3. **Strict Controlled Analytical Method Catalog Enforcement (`POST/PUT /api/lab-reports`):**
   - Any non-empty `LabResultInput.method` must match an **active** `code` in `/api/analytical-methods?activeOnly=true` (case-insensitive lookup normalized to canonical `code`; unknown or deactivated methods return `400 ValidationProblem` keyed at `payload.resultSets[i].results[j].method`).
4. **Schema-3 Evidence & Report Review Contracts:**
   - `ResidueReportSelection` and `ResidueSourceGroupVersion` move from `schemaVersion: 2` (`profileCode`, `profileRuleId`, `profileSettingId`, `profileBindings`) to `schemaVersion: 3` (`packCode`, `packVersionId`, `packAdoptionId`, `methodPolicyVersionId`, `factorVersionId`, `packBindings`, and `profileCode = "PACK:{packCode}:{substanceId}"`).
   - `POST /api/lab-reports/{id}/residue-review/preview` and `/confirm` now return `pack` (`ResidueReportReviewPackSummary`) and `adoption` (`ResidueReportReviewAdoptionSummary`) instead of `profile` and `setting`.
5. **F12 Residue Change Cause Kinds:**
   - `ResidueChangeDetail.changeKind` adds `PACK_PUBLISHED` (global cause) and `PACK_ADOPTED` (company cause), replacing `PROFILE_PUBLISHED`, `PROFILE_RETIRED`, and `POLICY_ADOPTION` for new publications.
   - `ResidueRuleReference.kind` emits `"PACK"`, `"PACK_ADOPTION"`, `"METHOD_POLICY"`, `"SUBSTANCE_FACTOR"`, `"MASS_DEFAULT"` with granular `componentKey` values (`"pack"`, `"adoption"`, `"method-policy:{methodCode}"`, `"factor:{stepId}"`, `"override:{stepId}"`, `"mass-default:{stepId}"`).

---

## 2. Exact New Endpoints & TypeScript Interfaces

### 2.1 Endpoint Map (`src/api/residue.ts`)

| Operation | Method & Path | Authorization | Query Params |
| --- | --- | --- | --- |
| List analytical methods | `GET /api/analytical-methods` | Any of `residue.policy.manage`, `residue.evaluate`, `lab.write`, or `lab.read` | `?activeOnly=true` |
| Create analytical method | `POST /api/analytical-methods` | `residue.policy.manage` (`Administrator`) | — |
| Toggle method status | `PATCH /api/analytical-methods/{id}/status` | `residue.policy.manage` (`Administrator`) | — |
| List / Get method policies | `GET /api/residue-method-policies`, `GET /api/residue-method-policies/{id}` | `residue.policy.manage` or `residue.evaluate` | `?methodId={uuid}` |
| Publish method policy | `POST /api/residue-method-policies` | `residue.policy.manage` (`Administrator`) | — |
| List / Get mass defaults | `GET /api/residue-mass-defaults`, `GET /api/residue-mass-defaults/{id}` | `residue.policy.manage` or `residue.evaluate` | `?commodityId={uuid}` |
| Publish mass default | `POST /api/residue-mass-defaults` | `residue.policy.manage` (`Administrator`) | — |
| List / Get substance factors | `GET /api/residue-substance-factors`, `GET /api/residue-substance-factors/{id}` | `residue.policy.manage` or `residue.evaluate` (returns system + own-company rows) | `?commodityId={uuid}&substanceId={uuid}` |
| Publish substance factor | `POST /api/residue-substance-factors` | `companyId === null` → `Administrator`; `companyId !== null` → `CustomerManager` (own company) | — |
| List / Get commodity packs | `GET /api/residue-packs`, `GET /api/residue-packs/{id}` | `residue.policy.manage` or `residue.evaluate` | `?commodityId={uuid}&code={str}` |
| Publish commodity pack | `POST /api/residue-packs` | `residue.policy.manage` (`Administrator`) | — |
| List / Get company adoptions | `GET /api/residue-pack-adoptions`, `GET /api/residue-pack-adoptions/{id}` | Customer-scoped (`CustomerManager`, `ExportStaff`) | — |
| Publish pack adoption | `POST /api/residue-pack-adoptions` | `residue.company-policy.manage` (`CustomerManager`) | — |

### 2.2 TypeScript Interfaces

```ts
export interface ResidueProcessStep {
  id: string;
  process:
    | "DRYING"
    | "MILLING"
    | "BLENDING"
    | "BAGGING"
    | "MERGE"
    | "CUSTODY_INGRESS"
    | "CUSTODY_WITHDRAW";
  inputStage: string;
  outputStage: string;
  outputFraction: string;
  conditions: string; // default "UNCONDITIONAL"
  factorLower: string; // exact decimal string; must be "1" for mass defaults
  factorUpper: string;
  factorSemantics: "STEP_CONCENTRATION" | "CUMULATIVE_CONCENTRATION";
  anchorStage: string | null; // required iff CUMULATIVE_CONCENTRATION
  homogeneousMixing: boolean;
}

export interface AnalyticalMethod {
  id: string;
  code: string;
  displayName: string;
  isActive: boolean;
  createdBy?: string | null;
  createdAt: string;
}

export interface CreateAnalyticalMethodRequest {
  id: string;
  code: string;
  displayName: string;
}

export interface SetAnalyticalMethodStatusRequest {
  isActive: boolean;
}

export interface ResidueMethodPolicyVersion {
  id: string;
  methodId: string;
  methodCode: string;
  versionNo: number;
  supersedesId: string | null;
  numericInterpretationKind:
    | null
    | "NUMERIC_ABSOLUTE_UNCERTAINTY"
    | "NUMERIC_RELATIVE_UNCERTAINTY";
  relativeUncertaintyPercent: string | null;
  relativeUncertaintyAtZero: boolean;
  belowLimit: boolean;
  ndThresholdKind: null | "REPORTING_THRESHOLD" | "LOD" | "LOQ";
  effectiveFrom: string;
  effectiveTo: string | null;
  evidenceRef?: string | null;
  note?: string | null;
  publishedBy?: string | null;
  publishedAt?: string | null;
}

export interface ResidueMassDefaultVersion {
  id: string;
  commodityId: string;
  versionNo: number;
  supersedesId: string | null;
  steps: ResidueProcessStep[]; // BLENDING, BAGGING, MERGE, CUSTODY_INGRESS, CUSTODY_WITHDRAW (factor = "1")
  effectiveFrom: string;
  effectiveTo: string | null;
  evidenceRef?: string | null;
  note?: string | null;
  publishedBy?: string | null;
  publishedAt?: string | null;
}

export interface ResidueSubstanceFactorVersion {
  id: string;
  companyId: string | null; // null = Admin system factor; non-null = Company override
  commodityId: string;
  substanceId: string;
  versionNo: number;
  supersedesId: string | null;
  residueDefinition: string;
  unit: "mg/kg";
  decimalPlaces: number; // 0..18
  steps: ResidueProcessStep[]; // DRYING, MILLING
  massOverrides: ResidueProcessStep[]; // optional BLENDING/BAGGING/MERGE/CUSTODY_*
  asReceivedConfirmed: boolean;
  effectiveFrom: string;
  effectiveTo: string | null;
  evidenceRef?: string | null; // required when companyId !== null
  note?: string | null;
  // Required when companyId !== null (Company Override formal review envelope):
  applicabilityStatement?: string | null;
  reviewedBy?: string | null;
  reviewAuthority?: string | null;
  reviewedAt?: string | null;
  publishedBy?: string | null;
  publishedAt?: string | null;
}

export interface ResiduePackVersion {
  id: string;
  code: string;
  commodityId: string;
  versionNo: number;
  supersedesId: string | null;
  massDefaultVersionId: string;
  methodPolicyVersionIds: string[];
  factorVersionIds: string[]; // >= 1 system factors
  asReceivedConfirmed: boolean;
  effectiveFrom: string;
  effectiveTo: string | null;
  evidenceRef: string;
  applicabilityStatement: string;
  reviewedBy: string;
  reviewAuthority: string;
  reviewedAt: string;
  publishedBy?: string | null;
  publishedAt?: string | null;
}

export interface ResiduePackDetail extends ResiduePackVersion {
  massDefault: ResidueMassDefaultVersion | null;
  methodPolicies: ResidueMethodPolicyVersion[];
  factors: ResidueSubstanceFactorVersion[];
}

export interface ResiduePackAdoptionVersion {
  id: string;
  companyId: string;
  packCode: string;
  packVersionId: string;
  versionNo: number;
  supersedesId: string | null;
  overrideFactorVersionIds: string[];
  effectiveFrom: string;
  effectiveTo: string | null;
  evidenceRef: string;
  applicabilityStatement: string;
  reviewedBy: string;
  reviewAuthority: string;
  reviewedAt: string;
  publishedBy?: string | null;
  publishedAt?: string | null;
}

export interface ResiduePackAdoptionDetail extends ResiduePackAdoptionVersion {
  pack: ResiduePackDetail | null;
  overrides: ResidueSubstanceFactorVersion[];
}
```

### 2.3 Breaking Schema-3 Evidence & Report Review Interfaces

```ts
export interface ResiduePackBinding {
  sourceId: string;
  packVersionId: string;
  packAdoptionId: string;
  factorVersionId: string;
}

export interface ResidueReportReviewPackSummary {
  id: string;
  code: string;
  versionNo: number;
  residueDefinition: string;
  evidenceRef: string;
  applicabilityStatement: string;
  reviewedBy: string;
  reviewAuthority: string;
  reviewedAt: string;
}

export interface ResidueReportReviewAdoptionSummary {
  id: string;
  versionNo: number;
  hasOverride: boolean;
  evidenceRef: string;
  reviewedBy: string;
  reviewAuthority: string;
  reviewedAt: string;
}

export interface ResidueReportReview {
  reportId: string;
  effectiveFrom: string;
  rows: {
    input: ResidueReportReviewRow;
    label: string;
    rawUncertainty: string | null;
    pack: ResidueReportReviewPackSummary | null;
    adoption: ResidueReportReviewAdoptionSummary | null;
    assessment: { lower: string | null; upper: string | null; unit: string } | null;
    reasons: string[];
    conflictingResults: { resultId: string; label: string; selectionId?: string | null }[];
    existingSelections: { resultId: string; label: string; selectionId: string | null }[];
    published: boolean;
  }[];
}

export interface ResidueReportSelection {
  id: string;
  companyId: string;
  sourceId: string;
  substanceId: string;
  selectedResultId: string;
  supersededResultIds: string[];
  residueDefinition: string;
  absoluteUncertainty: string | null;
  reportingThreshold: string | null;
  effectiveFrom: string;
  effectiveTo: string | null;
  supersedesId: string | null;
  evidenceRef: string;
  applicabilityStatement: string;
  reviewedBy: string;
  reviewAuthority: string;
  reviewedAt: string;
  publishedBy?: string | null;
  publishedAt?: string | null;
  bindingReportId?: string | null;
  packCode?: string | null;
  packVersionId?: string | null;
  packAdoptionId?: string | null;
  methodPolicyVersionId?: string | null;
  factorVersionId?: string | null;
  bindingRequest?: string | null;
  bindingFingerprint?: string | null;
  bindingNote?: string | null;
  schemaVersion: 3;
  asReceivedConfirmed: boolean;
  profileCode?: string | null; // "PACK:{packCode}:{substanceId}"
  laboratoryMethod?: string | null;
}

export interface ResidueSourceGroupVersion {
  id: string;
  companyId: string;
  code: string;
  versionNo: number;
  substanceId: string;
  sourceIds: string[];
  productStage: "RAW_PADDY";
  productIdentity: "RAW_PADDY";
  residueDefinition: string;
  lower: string;
  upper: string;
  unit: "mg/kg";
  precedence: "DIRECT_FIRST" | "GROUP_FIRST" | "UNTESTED_ONLY";
  supportingResultIds: string[];
  effectiveFrom: string;
  effectiveTo: string | null;
  supersedesId: string | null;
  evidenceRef: string;
  applicabilityStatement: string;
  reviewedBy: string;
  reviewAuthority: string;
  reviewedAt: string;
  publishedBy?: string | null;
  publishedAt?: string | null;
  decimalPlaces: number;
  schemaVersion: 3;
  asReceivedConfirmed: boolean;
  packCode: string;
  profileCode?: string | null; // "PACK:{packCode}:{substanceId}"
  packBindings?: ResiduePackBinding[] | null;
}
```

---

## 3. Exact `GrainLedger-Frontend` Files to Update

1. **`src/api/residue.ts`**
   - Remove `getRules`, `createRule`, `getRule`, `retireRule`, `getPolicySettings`, `getPolicySetting`, `batchPolicySettings` and Schema-2 interfaces.
   - Add endpoints and TypeScript interfaces from Section 2 (`getAnalyticalMethods`, `createAnalyticalMethod`, `setAnalyticalMethodStatus`, `getMethodPolicies`, `createMethodPolicy`, `getMassDefaults`, `createMassDefault`, `getSubstanceFactors`, `createSubstanceFactor`, `getPacks`, `getPack`, `createPack`, `getPackAdoptions`, `getPackAdoption`, `adoptPack`).
   - Update `ResidueReportReview`, `ResidueReportSelection`, and `ResidueSourceGroupVersion` to Schema 3.

2. **`src/features/compliance/pages/ResidueProfilesPage.tsx` & `src/features/compliance/components/ResidueProfileEditor.tsx`**
   - Replace the monolithic rule list/editor with a 4-tab Admin workspace:
     1. *Mass-Conservation Defaults* (`/api/residue-mass-defaults`)
     2. *Analytical Methods & Lab Policies* (`/api/analytical-methods` + `/api/residue-method-policies`)
     3. *Processing Factors Matrix* (substances × 5 chemical factors: `DRYING`, `MILLING` × `HEAD_RICE`/`BROKEN_RICE`/`BRAN`/`HUSK`, scalar or `[low, high]`, plus optional advanced drawer for `CUMULATIVE_CONCENTRATION` + `anchorStage`, custom `conditions`, and per-substance `massOverrides` via `/api/residue-substance-factors`)
     4. *Commodity Policy Packs* (compose Mass Default + Method Policies + System Factors under one formal review envelope, publish `v1 → v2` via `/api/residue-packs`)

3. **`src/features/compliance/pages/CompanyResiduePoliciesPage.tsx`**
   - Replace per-series adoption controls (`batchPolicySettings`) with pack adoption and upgrade controls (`/api/residue-pack-adoptions`). Require the review fields and confirmation before publication; do not describe this as one-click adoption.
   - Add an inline **Company Factor Override** cell editor. Load the latest company factor series for the commodity and substance, including factors published through other packs, before choosing `versionNo` and `supersedesId`. Publish the company-scoped factor with formal review metadata, then publish an adoption that pins it. If the second publication fails, show the published factor and allow the adoption to be retried without publishing the factor again.
   - Show the pack's evidence, applicability, reviewer, effective period, component versions, and existing company overrides before the user confirms adoption. Do not silently substitute pack evidence for company-specific evidence without showing the values that will be submitted.
   - Retain the adoption request ID and exact payload for an uncertain retry by the same actor. A changed payload or a new ID is not the same retry.

4. **`src/features/compliance/components/LabReportEditor.tsx` (and `LabSampleRegistrationPage` / `LabResultsPage` if hosting `LabReportEditor`)**
   - Fetch `/api/analytical-methods?activeOnly=true` and replace free-text `method` inputs, including section defaults and row methods, with a controlled selector. Display an existing inactive or unknown value for context, but require the user to replace or clear it before saving: the API rejects non-empty inactive and unknown methods on both create and update.
   - Update CSV/TSV import validation in `src/features/compliance/model/labCsv.ts` or the editor preview to flag unrecognized and inactive method codes before submit. Preserve the server's field-level validation errors.
   - Provide a searchable substance catalog selector rather than requiring a user to enter a substance UUID. Preserve the printed test parameter separately from the selected catalog substance.

5. **`src/features/compliance/pages/ResidueEvidencePage.tsx` & `src/features/compliance/components/LabResidueReview.tsx`**
   - Update `LabResidueReview` to read `row.pack` and `row.adoption` instead of `row.profile` and `row.setting`.
   - Update selection and source-group forms to send `schemaVersion: 3`, `packCode`, and the required as-received confirmation. The server derives `profileCode` and resolves pack bindings; do not ask users to enter those values.
   - For each source, explain that the adopted pack must be eligible for its commodity and receipt time. Surface missing, ambiguous, or incompatible adoptions and, for report selections, missing compatible method policies. Group publication requires an eligible pack for every source.
   - Distinguish the original confirmation outcome from the current binding state. After exception review publishes a binding, refresh or label the original unresolved warning as historical so it does not contradict the confirmed binding.
   - Support explicit review of reported uncertainty in the original unit, then refresh the preview before binding. Show the resulting interval and preserve the original report value.

6. **`src/features/compliance/pages/ResidueRiskPage.tsx`**
   - Map `PACK_PUBLISHED` and `PACK_ADOPTED` in `changeKind` labels/badges alongside legacy `PROFILE_PUBLISHED` / `POLICY_ADOPTION` (for historical rows), and render `ResidueRuleReference.componentKey` badges (`pack`, `adoption`, `method-policy:*`, `factor:*`, `override:*`, `mass-default:*`).

7. **Cutover coverage and policy lifecycle**
   - Update `tests/api/api-audit-contracts.test.ts` and `tests/fixtures/ApiAuditPreview.tsx`, which still reference removed routes.
   - The mobile clients in `mobile/grainledger/src/services/endpoints/residue.ts` and `mobile/grainledger/src/services/api.ts` also call removed endpoints. They remain incompatible until migrated; mobile changes are outside this web handoff.
   - Do not carry over the old rule retirement action. The pack API exposes no retirement endpoint; show effective windows and version history rather than presenting an unsupported action.
   - Policy list filters are described in the generated OpenAPI document. Use the query names in Section 2.1 when generating or implementing clients.

8. **Usability and safe publication**
   - Make the policy workspace discoverable from the compliance navigation, rather than hiding it under ledger setup and catalog basics. Use consistent names for the workspace and its navigation entry.
   - Explain disabled actions next to the action, including missing review fields, confirmation, component selection, and effective dates. Keep review context visible when editing an override.
   - Label every override action with its substance and processing step for assistive technology. Show the source of each factor and its pinned version.
   - Review effective windows and component versions before publication. Make clear that publishing a factor and pinning it in an adoption are separate operations.
   - Preserve full precision in factor inputs and display, and validate scalar and range syntax before submitting.

9. **Pre-existing ESLint Errors to Clean Up in `GrainLedger-Frontend`**
   - `src/app/layout/AppSidebar.tsx:171` (and surrounding callback dependencies)
   - `src/features/export/pages/BlendPlanRequestPage.tsx:38,44,750`
   - `src/features/export/pages/BlendPlanReviewPage.tsx:47`
