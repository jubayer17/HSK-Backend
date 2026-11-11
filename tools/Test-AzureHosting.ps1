param([Parameter(Mandatory)][string]$ResourceGroup, [Parameter(Mandatory)][string]$AppName)
$ErrorActionPreference = 'Stop'
# Read-only verification: configuration in Git alone does not prove the live app uses the required plan.
if (-not (Get-Command az -ErrorAction SilentlyContinue)) { throw 'Install Azure CLI and sign in before checking live hosting.' }
$siteJson = az functionapp show --resource-group $ResourceGroup --name $AppName --output json
if ($LASTEXITCODE -ne 0) { throw 'Cannot read the Azure Function App.' }
$site = $siteJson | ConvertFrom-Json
$planJson = az appservice plan show --ids $site.serverFarmId --output json
if ($LASTEXITCODE -ne 0) { throw 'Cannot read the hosting plan.' }
$plan = $planJson | ConvertFrom-Json
if ($plan.sku.name -ne 'Y1' -or $plan.reserved) { throw 'The final decision requires a Windows Consumption (Y1) plan.' }
if ($site.kind -match 'container') { throw 'The app must be deployed as code, not as a container.' }
if (-not $site.httpsOnly) { throw 'HTTPS-only access is not enabled.' }
[PSCustomObject]@{ App = $site.name; Sku = $plan.sku.name; Region = $site.location; HttpsOnly = $site.httpsOnly }
