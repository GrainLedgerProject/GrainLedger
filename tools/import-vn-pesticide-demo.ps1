param(
    [Parameter(Mandatory = $true)][string]$WorkbookPath,
    [string]$BaseUrl = 'http://127.0.0.1:5080',
    [Parameter(Mandatory = $true)][string]$Password,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$culture = [Globalization.CultureInfo]::InvariantCulture
$archive = [IO.Compression.ZipFile]::OpenRead($WorkbookPath)
try {
    function Read-XmlEntry([string]$name) {
        $entry = $archive.GetEntry($name)
        if ($null -eq $entry) { throw "Workbook entry missing: $name" }
        $reader = [IO.StreamReader]::new($entry.Open())
        try { return [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
    }
    $sharedXml = Read-XmlEntry 'xl/sharedStrings.xml'
    $ns = [Xml.XmlNamespaceManager]::new($sharedXml.NameTable)
    $ns.AddNamespace('x', 'http://schemas.openxmlformats.org/spreadsheetml/2006/main')
    $strings = @($sharedXml.SelectNodes('//x:si', $ns) | ForEach-Object { $_.InnerText })
    $sheet = Read-XmlEntry 'xl/worksheets/sheet1.xml'
    $rows = @(
        foreach ($row in $sheet.SelectNodes('//x:row', $ns)) {
            if ([int]$row.r -lt 8) { continue }
            $values = @{}
            foreach ($cell in $row.SelectNodes('x:c', $ns)) {
                $column = $cell.r -replace '[0-9]', ''
                $value = $cell.SelectSingleNode('x:v', $ns)
                $values[$column] = if ($cell.t -eq 's') { $strings[[int]$value.InnerText] } elseif ($null -ne $value) { $value.InnerText } else { '' }
            }
            if ([string]::IsNullOrWhiteSpace($values.E)) { continue }
            [pscustomobject]@{
                Category = [string]$values.C; Substance = [string]$values.D
                Product = [string]$values.E; Target = [string]$values.F
                Concentration = [decimal]::Parse($values.G, $culture)
                ConcentrationUnit = if ($values.H -eq '% w/w') { '%' } else { ([string]$values.H).ToUpperInvariant() }
                MaxDose = [decimal]::Parse($values.J, $culture)
                ProductUnit = if ($values.K -eq 'L/ha') { 'L' } else { 'KG' }
                PhiDays = if ([string]::IsNullOrWhiteSpace($values.N)) { 14 } else { [int]$values.N }
                PhiWasMissing = [string]::IsNullOrWhiteSpace($values.N)
            }
        }
    )
} finally { $archive.Dispose() }

if ($rows.Count -ne 78) { throw "Expected 78 workbook data rows; found $($rows.Count)." }
$products = @($rows | Group-Object Product)
$substances = @($rows | Select-Object -ExpandProperty Substance -Unique)
Write-Output "Workbook: $($rows.Count) rows, $($products.Count) products, $($substances.Count) substances, $(@($rows | Where-Object PhiWasMissing).Count) missing PHI filled with simulated 14 days. Low-dose columns are ignored."
if ($DryRun) { return }

function Invoke-Api([string]$method, [string]$path, $body, [string]$token) {
    $headers = @{ Authorization = "Bearer $token" }
    $arguments = @{ Uri = "$BaseUrl$path"; Method = $method; Headers = $headers; TimeoutSec = 30 }
    if ($null -ne $body) {
        $arguments.ContentType = 'application/json'
        $arguments.Body = ConvertTo-Json -InputObject $body -Depth 12 -Compress
    }
    try { return Invoke-RestMethod @arguments }
    catch { throw "API $method $path failed: $($_.ErrorDetails.Message) $($_.Exception.Message) Body: $($arguments.Body)" }
}
function Login([string]$email) {
    $body = @{ email = $email; password = $Password } | ConvertTo-Json -Compress
    return (Invoke-RestMethod -Uri "$BaseUrl/api/auth/login" -Method Post -ContentType 'application/json' -Body $body -TimeoutSec 30).accessToken
}

$adminToken = Login 'admin@grainledger.local'
$managerToken = Login 'customer.manager@grainledger.local'
$marketList = Invoke-Api 'GET' '/api/markets?pageSize=100' $null $managerToken
$vn = @($marketList.items | Where-Object { $_.code -in @('VN', 'VNM', 'VIETNAM') -or $_.name -match 'Viet\s*Nam|Việt\s*Nam' })
if ($vn.Count -ne 1) { throw "Expected exactly one existing Vietnam market; found $($vn.Count)." }
$marketId = $vn[0].id

$substanceList = Invoke-Api 'GET' '/api/active-substances?pageSize=100' $null $adminToken
$substanceByName = @{}
foreach ($item in $substanceList.items) { $substanceByName[$item.name.Trim().ToUpperInvariant()] = $item.id }
$addedSubstances = 0
foreach ($name in $substances) {
    $key = $name.Trim().ToUpperInvariant()
    if ($substanceByName.ContainsKey($key)) { continue }
    $sha = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key))
    $code = 'DEMO-VN-' + [Convert]::ToHexString($sha).Substring(0, 12)
    $item = Invoke-Api 'POST' '/api/active-substances' @{ code = $code; name = $name.Trim() } $adminToken
    $substanceByName[$key] = $item.id
    $addedSubstances++
}

$catalog = Invoke-Api 'GET' "/api/pesticide-products?marketId=$marketId" $null $managerToken
$existingProducts = @{}
foreach ($item in $catalog.items) { $existingProducts[$item.name.Trim().ToUpperInvariant()] = $true }
$rules = Invoke-Api 'GET' "/api/preharvest/use-rules?marketId=$marketId" $null $managerToken
$existingRules = @{}
foreach ($rule in $rules.items) { $existingRules["$($rule.productName.Trim().ToUpperInvariant())|$($rule.substanceId)"] = $true }
$addedProducts = 0; $addedRules = 0
$source = 'SIMULATED DEMO: GrainLedger_VN_Rice_Application_Rates.xlsx; PHI and dose require label verification.'
foreach ($group in $products) {
    $productRows = @($group.Group)
    $productName = $group.Name.Trim()
    $productKey = $productName.ToUpperInvariant()
    if (-not $existingProducts.ContainsKey($productKey)) {
        $ingredients = @(
            foreach ($ingredientGroup in ($productRows | Group-Object Substance)) {
                $item = $ingredientGroup.Group[0]
                @{ substanceId = $substanceByName[$item.Substance.Trim().ToUpperInvariant()]; concentration = $item.Concentration; concentrationUnit = $item.ConcentrationUnit }
            }
        )
        $uses = @(
            foreach ($targetGroup in ($productRows | Group-Object Target)) {
                $targetRows = @($targetGroup.Group)
                @{ targetPest = $targetGroup.Name.Trim(); maxAmountPerHa = ($targetRows | Measure-Object MaxDose -Minimum).Minimum;
                   productUnit = $targetRows[0].ProductUnit; phiDays = [int](($targetRows | Measure-Object PhiDays -Maximum).Maximum);
                   phiSimulated = $true }
            }
        )
        Invoke-Api 'POST' '/api/pesticide-products' @{ marketId = $marketId; name = $productName;
            category = $productRows[0].Category; sourceReference = $source; ingredients = $ingredients; uses = $uses } $managerToken | Out-Null
        $addedProducts++
    }
    foreach ($ingredientGroup in ($productRows | Group-Object Substance)) {
        $substanceId = $substanceByName[$ingredientGroup.Name.Trim().ToUpperInvariant()]
        $ruleKey = "$productKey|$substanceId"
        if ($existingRules.ContainsKey($ruleKey)) { continue }
        $ingredientRows = @($ingredientGroup.Group)
        Invoke-Api 'POST' '/api/preharvest/use-rules' @{
            marketId = $marketId; substanceId = $substanceId; productName = $productName;
            productUnit = $ingredientRows[0].ProductUnit;
            maxAmountPerHa = ($ingredientRows | Measure-Object MaxDose -Minimum).Minimum;
            minimumDaysBeforeHarvest = [int](($ingredientRows | Measure-Object PhiDays -Maximum).Maximum);
            decision = 'ALLOWED'; sourceReference = $source;
            effectiveFrom = '2026-01-01'; effectiveTo = '2027-12-31'
        } $managerToken | Out-Null
        $addedRules++
    }
}
Write-Output "API import complete: $addedSubstances substances, $addedProducts product references, $addedRules simulated VN use rules added. Existing records were skipped."
