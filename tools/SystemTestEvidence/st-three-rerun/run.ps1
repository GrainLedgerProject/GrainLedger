param([Parameter(Mandatory=$true)][string]$Case,[string]$Output='SystemTestEvidence_2026-12-05/st-three-rerun/verified')
$env:GRAINLEDGER_PLAYWRIGHT_MODULE='C:/Program Files/WindowsApps/OpenAI.CodexPrimaryRuntime.v26-1204-861-0_26.1204.861.0_x64__3k8sg7r9htsxt/dependencies/node/node_modules/playwright'
$env:GRAINLEDGER_CHROMIUM_EXECUTABLE='C:/Users/LAPTOP/AppData/Local/ms-playwright/chromium-1208/chrome-win64/chrome.exe'
$env:GRAINLEDGER_TEST_FIXTURE=(Resolve-Path 'tmp/st-three-session.json').Path
$env:GRAINLEDGER_TEST_DB_CONTAINER='f23899db2c0c'
$env:GRAINLEDGER_TEST_OUTPUT=$Output
node (Join-Path $PSScriptRoot ($Case+'.cjs'))
exit $LASTEXITCODE
