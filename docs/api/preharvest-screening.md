# Preharvest screening before procurement

`ELIGIBLE_FOR_SAMPLING` means that a plot-season may be registered conditionally for sampling. It is not an MRL result, a laboratory finding, or approval to load an export container.

## Flow

1. Farmer submits actual pesticide applications with product, identified substance, amount, unit, treated area, and application date. Purchasing accepts the submission into the official spray history. If the Farmer reports no spraying, they submit an explicit no-spray declaration; Purchasing must confirm it. The no-spray declaration does not create a fictitious spray record.
2. Customer Manager records a reviewed use rule for the exact product, substance, intended market and effective application dates. The rule contains the maximum product amount per hectare, minimum days before harvest, allowed/prohibited decision, and source reference (including label version and buyer reference when applicable). Simulated demo rules must be labeled as such. Only Customer Manager can add a rule; it is append-only.
3. Purchasing records the **planned harvest date** and its source when creating a field review. The backend calculates the result from official spray history, pending Farmer submissions and effective reviewed rules. Manual checkbox claims no longer produce a favorable result.
4. A verified hard conflict, such as a prohibited product, excess application rate, or insufficient interval, produces `INELIGIBLE`. Missing or ambiguous rules, missing dose/area, pending Farmer submissions, or absence of an accepted no-spray declaration produces `REVIEW_REQUIRED`. Complete and nonconflicting evidence produces `ELIGIBLE_FOR_SAMPLING`.
5. At PRC registration, Purchasing enters the **actual harvest date** separately. The backend checks the current spray history, current rule fingerprint, and the actual date again. A changed rule or spray history makes the review stale. The PRC line stores the review ID and actual harvest date; a source-lot sample and lab result remain separate evidence.

The review API is `GET/POST /api/preharvest/reviews`; the rule API is `GET/POST /api/preharvest/use-rules`; the optional company gate is `GET/PUT /api/preharvest/policy`. Historical favorable reviews without the new evaluation snapshot are displayed as `REVIEW_REQUIRED` and cannot authorize a new PRC. Exact PRC request replay remains idempotent.
Review lists also mark previously favorable results as `REVIEW_REQUIRED` when the spray history or reviewed rule set has changed. The original recorded status remains in the response for audit.

## Limits and deployment

This screening compares recorded product use with reviewed use instructions and market restrictions. Product application rate cannot predict residue concentration in harvested rice. A suitable lab result is still needed for the export MRL decision. A plot-season's target market is provisional; the review records its own intended market and the export order determines its destination.

The `CapturePreharvestUseRules` migration creates the rule table. Applying it to a shared database requires a separate deployment approval. Until then, the updated API must not be deployed against the older schema.
