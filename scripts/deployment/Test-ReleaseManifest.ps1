# Tests the manifest-driven startup validation of Start-PaperSession.ps1 against a temporary fake app folder (deleted afterwards). Not elevated; touches nothing real.
# The valid case uses the repository's real strategy files; every invalid case must be REPORTED (not silently accepted). Exit code = number of failed cases.
param([string]$StrategySource = (Join-Path $PSScriptRoot '..\..\paper-engine-v2-strategies\execution-service'))
$ErrorActionPreference = 'Stop'
$tokens = $null; $errors = $null
$tree = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot 'Start-PaperSession.ps1'), [ref]$tokens, [ref]$errors)
Write-Host "syntax Start-PaperSession.ps1 : $($errors.Count) error(s)"
if ($errors.Count) { exit 1 }
$tree.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false) | ForEach-Object { . ([scriptblock]::Create($_.Extent.Text)) }

$root = Join-Path ([IO.Path]::GetTempPath()) ('nsl-manifest-' + [guid]::NewGuid().ToString('N'))
$failed = 0; $total = 0
function Fresh {
    Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
    $script:app = Join-Path $root 'app'; $script:ReleaseDir = Join-Path $root 'release'
    $script:strategyDir = "$app\Execution\paper-engine-v2-strategies\execution-service"
    New-Item -ItemType Directory -Force $strategyDir, $ReleaseDir | Out-Null
    Copy-Item "$StrategySource\*.json" $strategyDir
    Set-Content "$ReleaseDir\package.sha256.csv" "`"Hash`",`"File`"`n`"AA`",`"Execution\x.dll`""
    & (Join-Path $PSScriptRoot 'New-ReleaseManifest.ps1') -PackageDir $ReleaseDir -Commit ('a' * 40) -Release test -StrategyRelativeDir '..\app\Execution\paper-engine-v2-strategies\execution-service' | Out-Null
    $script:ReleaseManifestHash = (Get-FileHash "$ReleaseDir\release-manifest.json").Hash
    $script:manifest = $null; $script:expected = @(); $script:expectedVersions = @()
    $script:ExecutionCommit = ''; $script:PlatformCommit = ''
}
function Edit-Manifest([scriptblock]$edit) {
    $m = Get-Content -Raw "$ReleaseDir\release-manifest.json" | ConvertFrom-Json
    & $edit $m
    $m | ConvertTo-Json -Depth 6 | Set-Content "$ReleaseDir\release-manifest.json" -Encoding UTF8
    $script:ReleaseManifestHash = (Get-FileHash "$ReleaseDir\release-manifest.json").Hash       # the owner re-pinned: only the CONTENT is wrong
}
function Edit-Strategy([string]$file, [scriptblock]$edit) {
    $p = Join-Path $strategyDir $file; $j = Get-Content -Raw $p | ConvertFrom-Json; & $edit $j; $j | ConvertTo-Json -Depth 30 | Set-Content $p -Encoding UTF8
}
function Case([string]$title, [scriptblock]$arrange, [string]$expectPattern) {
    $script:total++
    Fresh; & $arrange
    $found = @(@(ManifestFailures) + @(if ($manifest) { StrategyFailures; PaperOnlyFailures }) | Where-Object { $_ })
    $ok = if ($expectPattern) { [bool]($found -match $expectPattern) } else { $found.Count -eq 0 }
    if ($ok) { Write-Host "PASS  $title" -ForegroundColor Green } else { $script:failed++; Write-Host "FAIL  $title -> $($found -join ' | ')" -ForegroundColor Red }
}

try {
    Case 'valid release: no failure, ten strategies enabled, eleven files' { } $null
    $total++
    Fresh; $null = ManifestFailures
    if ($expected.Count -eq 10 -and $expectedVersions.Count -eq 10 -and $ExecutionCommit -eq ('a' * 40) -and @($manifest.strategies).Count -eq 11) { Write-Host 'PASS  manifest yields the ten enabled ids/versions and the commit' -ForegroundColor Green } else { $failed++; Write-Host "FAIL  expected set: $($expected.Count)" -ForegroundColor Red }
    $total++
    if (@($manifest.strategies | Where-Object { $_.maxDailyTrades -ne 20 -or $_.maxDailyLoss -ne 10000 -or $_.lots -ne 2 -or $_.capital -ne 50000 }).Count -eq 0) { Write-Host 'PASS  every strategy: 2 lots, capital 50000, 20 trades, loss 10000' -ForegroundColor Green } else { $failed++; Write-Host 'FAIL  approved risk values' -ForegroundColor Red }
    $total++
    if (@($manifest.strategies | Where-Object { $_.avg5Parent }).Count -eq 5) { Write-Host 'PASS  five AVG5 variants carry their parent binding' -ForegroundColor Green } else { $failed++; Write-Host 'FAIL  AVG5 bindings' -ForegroundColor Red }

    Case 'manifest hash not pinned (UNSET) is refused' { $script:ReleaseManifestHash = 'UNSET' } 'not pinned'
    Case 'manifest differs from the pinned hash' { Add-Content "$ReleaseDir\release-manifest.json" ' ' } 'not the approved one'
    Case 'manifest missing' { Remove-Item "$ReleaseDir\release-manifest.json" } 'not found'
    Case 'strategy file edited (risk loss 1500)' { Edit-Strategy 'TOTAL_VOTE_5_OF_6.json' { param($j) $j.risk.maxDailyLoss = 1500 } } 'TOTAL_VOTE_5_OF_6: strategy file differs'
    Case 'strategy file edited (max trades 5)' { Edit-Strategy 'PRICE_FLOW_DELTA_5_10.json' { param($j) $j.risk.maxDailyTrades = 5 } } 'PRICE_FLOW_DELTA_5_10: strategy file differs'
    Case 'extra strategy file not in the release' { Copy-Item "$strategyDir\TOTAL_VOTE_5_OF_6.json" "$strategyDir\ROGUE.json" } 'ROGUE.json'
    Case 'strategy file missing' { Remove-Item "$strategyDir\FUT_OPT_VOTE_7_OF_9.json" } 'FUT_OPT_VOTE_7_OF_9: strategy file .* is missing'
    Case 'manifest approves different lots than the file' { Edit-Manifest { param($m) ($m.strategies | Where-Object id -eq 'FUT_DEPTH_L5_5_10').lots = 1 } } 'lots 2, approved 1'
    Case 'manifest approves different loss than the file' { Edit-Manifest { param($m) ($m.strategies | Where-Object id -eq 'TOTAL_ACTIVITY_5_10').maxDailyLoss = 1500 } } 'daily loss limit 10000, approved 1500'
    Case 'manifest approves a different version' { Edit-Manifest { param($m) ($m.strategies | Where-Object id -eq 'TOTAL_VOTE_5_OF_6').version = 3 } } 'version 4, approved 3'
    Case 'disabled strategy approved as enabled' { Edit-Manifest { param($m) ($m.strategies | Where-Object id -eq 'TOTAL_VOTE_4_OF_6').enabled = $true } } 'enabled False, approved True'
    Case 'AVG5 binding removed from the manifest' { Edit-Manifest { param($m) ($m.strategies | Where-Object id -eq 'TOTAL_VOTE_5_OF_6_AVG5').avg5Parent = $null } } "avg5Parent 'TOTAL_VOTE_5_OF_6', approved ''"
    Case 'AVG5 parent not an enabled strategy of the release' { Edit-Manifest { param($m) ($m.strategies | Where-Object id -eq 'TOTAL_VOTE_5_OF_6_AVG5').avg5Parent = 'TOTAL_VOTE_4_OF_6' } } 'is not an enabled strategy'
    Case 'manifest not paper-only' { Edit-Manifest { param($m) $m.paperOnly = $false } } 'paper-only'
    Case 'manifest with a malformed commit' { Edit-Manifest { param($m) $m.executionCommit = 'abc' } } 'not a 40-character commit'
    Case 'order-routing assembly in the Execution folder' { Set-Content "$app\Execution\NiftySignal.FlatTrade.dll" 'x' } 'order-routing assembly'
    Case 'live-routing setting in the Execution local settings' { Set-Content "$app\Execution\appsettings.Local.json" '{ "Execution": { "Enabled": true, "LiveOrders": true } }' } "forbidden live-routing setting 'LiveOrders'"
    Case 'ordinary Execution local settings are accepted' { Set-Content "$app\Execution\appsettings.Local.json" '{ "Execution": { "Enabled": true } }' } $null

    # no entry before 09:30 IST (the service starts at 09:25): Execution:EntryNotBefore must be shipped and not overridden to an earlier time
    function Gate([string]$title, [string]$shipped, [string]$local, [string]$expectPattern) {
        $script:total++
        Fresh
        if ($shipped) { Set-Content "$app\Execution\appsettings.json" $shipped }
        if ($local) { Set-Content "$app\Execution\appsettings.Local.json" $local }
        $found = @(EntryGateFailures | Where-Object { $_ })
        $ok = if ($expectPattern) { [bool]($found -match $expectPattern) } else { $found.Count -eq 0 }
        if ($ok) { Write-Host "PASS  $title" -ForegroundColor Green } else { $script:failed++; Write-Host "FAIL  $title -> $($found -join ' | ')" -ForegroundColor Red }
    }
    Gate 'entry gate 09:30 shipped: accepted' '{ "Execution": { "EntryNotBefore": "09:30" } }' '' $null
    Gate 'entry gate 09:30:00 with seconds: accepted' '{ "Execution": { "EntryNotBefore": "09:30:00" } }' '' $null
    Gate 'entry gate later local override (09:45): accepted' '{ "Execution": { "EntryNotBefore": "09:30" } }' '{ "Execution": { "EntryNotBefore": "09:45" } }' $null
    Gate 'entry gate missing everywhere: refused' '{ "Execution": { "Enabled": false } }' '{ "Execution": { "Enabled": true } }' 'not set'
    Gate 'entry gate files absent: refused' '' '' 'not set'
    Gate 'entry gate shipped 09:30 but local override 09:20: refused' '{ "Execution": { "EntryNotBefore": "09:30" } }' '{ "Execution": { "EntryNotBefore": "09:20" } }' 'earlier than 09:30'
    Gate 'entry gate malformed: refused' '{ "Execution": { "EntryNotBefore": "soon" } }' '' 'not set'

    # a package list that names the manifest or a startup script would make the pin circular: the generator must refuse it
    foreach ($circular in 'release-manifest.json', 'Execution\release-manifest.json', 'Execution/release-manifest.json', 'Start-PaperSession.ps1', 'Scripts\Start-PaperSession.ps1', 'Scripts/deployment/Set-PaperExecution.ps1', 'a\b\New-ReleaseManifest.ps1') {
        $total++
        Fresh
        Add-Content "$ReleaseDir\package.sha256.csv" "`"BB`",`"$circular`""
        $refused = $false
        try { & (Join-Path $PSScriptRoot 'New-ReleaseManifest.ps1') -PackageDir $ReleaseDir -Commit ('a' * 40) -Release test -StrategyRelativeDir '..\app\Execution\paper-engine-v2-strategies\execution-service' } catch { $refused = $_.Exception.Message -match 'circular' }
        if ($refused) { Write-Host "PASS  generator refuses a package list that names $circular" -ForegroundColor Green } else { $failed++; Write-Host "FAIL  generator accepted a package list that names $circular" -ForegroundColor Red }
    }

    # the running service's loaded strategies (log line id@version) must equal the manifest
    function CurrentLines { param($s, $p) $script:lines }
    $total++; Fresh; $null = ManifestFailures
    $script:lines = $expectedVersions | ForEach-Object { $i, $v = $_ -split '@'; "2026-12-07 09:25:10 Strategy ""$i"" v$v ENABLED hash x" }
    $bad = @(); foreach ($line in $lines) { if ($line -cmatch 'Strategy "?([A-Z0-9_]+)"? v(\S+?)"? "?ENABLED') { $bad += "$($Matches[1])@$($Matches[2])" } }
    if (($bad | Sort-Object) -join ',' -ceq ($expectedVersions -join ',')) { Write-Host 'PASS  the loaded-strategy log pattern yields id@version equal to the manifest' -ForegroundColor Green } else { $failed++; Write-Host "FAIL  log pattern: $($bad -join ',')" -ForegroundColor Red }
}
finally { Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue }
Write-Host "$total case(s) run, $failed case(s) failed"
exit $failed
