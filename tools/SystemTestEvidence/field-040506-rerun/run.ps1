param([string]$Script='run',[string]$Output='SystemTestEvidence_2026-12-05/field-040506-rerun/verified')
$env:GRAINLEDGER_PLAYWRIGHT_MODULE='C:/Program Files/WindowsApps/OpenAI.CodexPrimaryRuntime.v26-1204-861-0_26.1204.861.0_x64__3k8sg7r9htsxt/dependencies/node/node_modules/playwright'
$env:GRAINLEDGER_CHROMIUM_EXECUTABLE='C:/Users/LAPTOP/AppData/Local/ms-playwright/chromium_headless_shell-1208/chrome-headless-shell-win64/chrome-headless-shell.exe'
$env:GRAINLEDGER_TEST_FIXTURE=(Resolve-Path 'tmp/st-field-040506-session.json').Path
$env:GRAINLEDGER_TEST_OUTPUT=$Output
node (Join-Path $PSScriptRoot ($Script+'.cjs'))
exit $LASTEXITCODE
