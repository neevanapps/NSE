<#
.SYNOPSIS
  Builds release-manifest.json for Start-PaperSession.ps1 from an approved release package. Read-only on the package; writes only the manifest file.
.DESCRIPTION
  The package folder is the one the release hash list (package.sha256.csv) describes, with the Execution strategy files at
  Execution\paper-engine-v2-strategies\execution-service. Strategy identity, version, enabled state, quantity, capital, risk and AVG5 parent are read FROM THE FILES;
  their SHA-256 is computed on the packaged bytes. The owner reviews the manifest, then pins its hash (Get-FileHash) in Start-PaperSession.ps1 (ReleaseManifestHash).
  Nothing is applied to any machine by this script.
.EXAMPLE
  .\New-ReleaseManifest.ps1 -PackageDir D:\NiftySignal\deployment\release -Commit <40-hex> -Release 2026-12-07
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDir,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$Commit,
    [Parameter(Mandatory)][string]$Release,
    [string]$StrategyRelativeDir = 'Execution\paper-engine-v2-strategies\execution-service',
    [string]$OutFile
)
$ErrorActionPreference = 'Stop'
$list = Join-Path $PackageDir 'package.sha256.csv'
if (-not (Test-Path -LiteralPath $list)) { throw "package.sha256.csv not found in $PackageDir" }
$dir = Join-Path $PackageDir $StrategyRelativeDir
if (-not (Test-Path -LiteralPath $dir)) { throw "strategy folder not found: $dir" }
$strategies = foreach ($f in Get-ChildItem -LiteralPath $dir -Filter '*.json' -File | Sort-Object Name) {
    $s = Get-Content -Raw -LiteralPath $f.FullName | ConvertFrom-Json
    [ordered]@{
        id = $s.strategyId; version = $s.version; file = $f.Name; sha256 = (Get-FileHash -LiteralPath $f.FullName).Hash
        enabled = [bool]$s.enabled; capital = $s.capital.virtualCapital; lots = $s.quantity.lots
        maxDailyTrades = $s.risk.maxDailyTrades; maxDailyLoss = $s.risk.maxDailyLoss; avg5Parent = $s.avg5Parent
    }
}
$manifest = [ordered]@{
    schemaVersion = 1; release = $Release; platformCommit = $Commit; executionCommit = $Commit
    packageListHash = (Get-FileHash -LiteralPath $list).Hash
    paperOnly = $true
    forbiddenSettingKeys = @('LiveOrders', 'LiveTrading', 'BrokerOrders', 'PlaceOrders', 'RealOrders')
    strategies = @($strategies)
}
if (-not $OutFile) { $OutFile = Join-Path $PackageDir 'release-manifest.json' }
$manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $OutFile -Encoding UTF8
Write-Host "manifest written: $OutFile"
Write-Host "SHA-256 to pin as ReleaseManifestHash: $((Get-FileHash -LiteralPath $OutFile).Hash)"
