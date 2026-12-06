# Corrected system-test harness — 2026-12-06

Backend and frontend application source were not edited. The backend working tree was clean after the run. No shared database was used or changed.

## Verified live results

The final fresh fixture run completed with process exit code 0: **5 checks passed, 0 failed**. Raw outputs: `verified-rerun/results.json`; server readback: `verified-rerun/execution.json`; screenshots: `order-form.png`, `two-loads.png`.

| Check | Actual output |
|---|---|
| ST-08 bagging conservation oracle | Old custody lot 0 kg; bag 5 kg; newly identified custody lots total 20 kg; original source contributions 10 + 15 kg |
| Create-order locator | Actual create-order dialog opened using a button locator |
| ST-15 unauthorized approval | Valid expectedDecisionVersion field; ExportStaff request returned HTTP 403 |
| MRL unit setup | MG/KG created with HTTP 201, read back with HTTP 200 and RESIDUE_CONCENTRATION kind |
| ST-16 two consecutive UI loads | 4 kg and 6 kg POSTs each HTTP 200; persisted loaded 10 kg, remaining 0 kg, exactly two loads, UI 100% |

These are focused checks, **not five complete ST case passes**. ST-08 still lacks the complete UI production chain, ST-15 the complete history oracle, and ST-16 replay/closure coverage. No historical case status was changed.

## Script edits

- `export-system2/execute.cjs`: acknowledge latest snapshot before second load; use `/closure` route.
- `export-system2/dossier-trace.cjs`: create-order action is a button, not a link.
- `export-system2/plan-approve.cjs`: approval uses `expectedDecisionVersion`.
- `export-system2/infeasible-publish.cjs`: prepare MG/KG reference unit before creating MRL limits.
- `ledger-playwright/followup.cjs`: read newly identified custody lots for conservation; stop correction follow-ups after rejected request; return nonzero on caught failures.
- `ledger-playwright/split.cjs`: return nonzero on failed conservation or exception.
- `nfr-live-2/continuity.cjs`: explicit restart executable/JSON arguments replace an assumed shell-only o2ctl command; missing configuration is BLOCKED, not PASS.

Eight JavaScript files, including the new runner, passed `node --check`. The original Linux scripts retain historical ports, IDs and dependencies; they were not all replayed as entire workflows. The portable fresh-fixture runner `live-rerun.cjs` executed the five checks above with live UI/API. The correction guard and restart changes were syntax-checked only; correction remains a product limitation and no restart test was claimed.

The existing plan-preview script already selects a draft and facility. Its historical hardcoded IDs must be replaced for a fresh fixture; this work does not claim a fresh plan-preview run.

## Environment and safety

- Windows, Node 24; .NET SDK 10.0.400; Docker 29.1.2.
- Backend checkout: `865dbca4d8e87ac66b0c5055771dfb051c393800`.
- Frontend checkout: `337a17d056d38f829eb2ad7604795a5f9cc4b8ce` (different from the historical evidence checkout).
- Backend was built in this task before fixture startup. Later fixtures used that build with `--no-build --no-restore`.
- Existing BrowserWorkflowHost and ApiFactory create a disposable PostgreSQL 17-alpine Testcontainers database. API/UI: `127.0.0.1:32881/32882`.
- Cookie sessions and data were synthetic fixture setup; not real credential login. The long-running host is not counted as a completed xUnit PASS.
- Playwright used locally installed Chromium 1208. The bundled default browser revision was absent, so an explicit installed executable was selected.
- Runner requires `isolatedTestData: true` and loopback origins. Session files contain cookies and are not published as evidence.

## Running the focused runner

Start a fresh existing BrowserWorkflowHost with GRAINLEDGER_BROWSER_CONTAINER_EXECUTION=true, its API URL on 32881 and UI URL on 32882. Start Vite with API_PROXY_TARGET pointing to that fixture. Do not point it at a normal application/shared database.

Set these environment variables before `node live-rerun.cjs`:

- `GRAINLEDGER_TEST_FIXTURE`: private BrowserWorkflowHost session JSON path.
- `GRAINLEDGER_PLAYWRIGHT_MODULE`: installed playwright module path, if not resolvable normally.
- `GRAINLEDGER_CHROMIUM_EXECUTABLE`: installed Chromium executable, if needed.
- `GRAINLEDGER_TEST_OUTPUT`: a new output directory to retain each attempt separately.
- Optional `GRAINLEDGER_TEST_FILTER`: substring selecting a check. Mutating checks need a fresh fixture.

Earlier attempts are retained separately. One runner error used a default warehouse instead of the lot's live position (403); another incorrectly parsed an empty 403 body as JSON. Both runner defects were fixed; the complete final fresh-fixture run passed.
