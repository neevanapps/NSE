<#
Standalone-metric research runner (docs/research/STANDALONE_METRICS_PREREGISTRATION.md). READ-ONLY against the tick database; writes only into -Out.

  Stage Pilot : derive the session dates, run the coverage gate for every date, select the two pilots with the PRE-REGISTERED rule
                (expiry pilot = 2026-09-22; non-expiry pilot = earliest-dated non-expiry session that passes the gate), run the frozen matrix on both
                pilots and aggregate them. Stops there so that coverage, metric recomputation and traces can be reviewed.
  Stage Full  : run the SAME frozen matrix on every other session that passed the gate (sessions already run by the same commit are reused),
                then aggregate everything.

NSE_RECORDED_SOURCE (the read-only tick database connection) must already be set in the environment. This script never prints or stores it.

  .\scripts\research-run.ps1 -Stage Pilot -Out artifacts\research
  .\scripts\research-run.ps1 -Stage Full  -Out artifacts\research -Parallel 3
#>
param(
    [Parameter(Mandatory = $true)][ValidateSet('Pilot', 'Full')][string]$Stage,
    [string]$Out = 'artifacts\research',
    [int]$Parallel = 1,
    [switch]$AllowDirty
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Set-Location $repo
if (-not $env:NSE_RECORDED_SOURCE) { throw 'NSE_RECORDED_SOURCE is not set (read-only tick database).' }

$branch = (git rev-parse --abbrev-ref HEAD).Trim()
$commit = (git rev-parse HEAD).Trim()
$dirty = (git status --porcelain)
Write-Host "branch $branch commit $commit tree $(if ($dirty) { 'DIRTY' } else { 'clean' })"
if ($dirty -and -not $AllowDirty) { throw 'The working tree is not clean; commit or pass -AllowDirty.' }

New-Item -ItemType Directory -Force $Out | Out-Null
$Out = (Resolve-Path $Out).Path
$started = Get-Date
function Stamp([string]$msg) { Write-Host ("[{0:HH:mm:ss}, +{1:N0} min] {2}" -f (Get-Date), ((Get-Date) - $started).TotalMinutes, $msg) }

Stamp 'building tools (Release)'
dotnet build tools\TradingRunDiff -c Release -v q | Out-Null
dotnet build tools\TradingResearchCoverage -c Release -v q | Out-Null
dotnet build tools\TradingResearchReport -c Release -v q | Out-Null
$runDll = Join-Path $repo 'tools\TradingRunDiff\bin\Release\net10.0\TradingRunDiff.dll'
$covDll = Join-Path $repo 'tools\TradingResearchCoverage\bin\Release\net10.0\TradingResearchCoverage.dll'
$repDll = Join-Path $repo 'tools\TradingResearchReport\bin\Release\net10.0\TradingResearchReport.dll'

# ---------------------------------------------------------------- sessions and coverage gates
$env:NSE_OUT = $Out
& dotnet $covDll *> (Join-Path $Out 'coverage-log.txt')
if ($LASTEXITCODE -ne 0) { throw 'session listing failed; see coverage-log.txt' }
$sessions = Import-Csv -Delimiter "`t" (Join-Path $Out 'sessions.tsv')
Stamp ("{0} snapshot dates: {1}" -f $sessions.Count, (($sessions | ForEach-Object { $_.date }) -join ', '))

function Invoke-Harness([string]$day, [string]$mode, [string]$dir) {
    $env:NSE_RUN_DAY = $day
    $env:NSE_RUN_MODE = $mode
    $env:NSE_OUT = $dir
    New-Item -ItemType Directory -Force $dir | Out-Null
    $log = Join-Path $dir "$mode-log-$day.txt"
    $p = Start-Process -FilePath dotnet -ArgumentList @($runDll) -NoNewWindow -PassThru -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    $null = $p.Handle      # caches the process handle; without it Windows PowerShell 5.1 reports a null ExitCode after WaitForExit
    return [pscustomobject]@{ Day = $day; Mode = $mode; Process = $p; Log = $log }
}

$gateDir = Join-Path $Out 'gate'
$gates = @{}
foreach ($s in $sessions) {
    $existing = Join-Path $gateDir "gate-$($s.date).txt"
    if (Test-Path $existing) { $gates[$s.date] = 'PASS'; continue }
    $job = Invoke-Harness $s.date 'gate' $gateDir
    $job.Process.WaitForExit()
    if ($job.Process.ExitCode -eq 0) { $gates[$s.date] = 'PASS' }
    else {
        $reason = ((Get-Content "$($job.Log).err" -ErrorAction SilentlyContinue) + (Get-Content $job.Log -ErrorAction SilentlyContinue) | Select-Object -Last 2) -join ' | '
        $gates[$s.date] = "FAIL (exit $($job.Process.ExitCode)): $reason"
    }
    Stamp "gate $($s.date): $($gates[$s.date])"
}

$lines = @('| Date | Weekly expiry | DTE | Expiry day | Gate | Detail |', '|---|---|---|---|---|---|')
foreach ($s in $sessions) {
    $detail = if ($gates[$s.date] -eq 'PASS') { (Get-Content (Join-Path $gateDir "gate-$($s.date).txt") -Raw).Trim() } else { '' }
    $lines += "| $($s.date) | $($s.weekly_expiry) | $($s.dte) | $($s.expiry_day) | $($gates[$s.date]) | $detail |"
}
$lines | Set-Content (Join-Path $Out 'coverage-table.md') -Encoding utf8
$passed = @($sessions | Where-Object { $gates[$_.date] -eq 'PASS' })
$exclusions = @($sessions | Where-Object { $gates[$_.date] -ne 'PASS' } | ForEach-Object { "$($_.date)`t$($gates[$_.date])" })
Set-Content -Path (Join-Path $Out 'exclusions.txt') -Value $exclusions -Encoding utf8

# ---------------------------------------------------------------- pre-registered pilot selection (coverage facts only; no outcome has been seen)
$expiryPilot = if ($passed | Where-Object { $_.date -eq '2026-09-22' -and $_.expiry_day -eq 'yes' }) { '2026-09-22' } else { ($passed | Where-Object { $_.expiry_day -eq 'yes' } | Sort-Object date | Select-Object -First 1).date }
$nonExpiryPilot = ($passed | Where-Object { $_.expiry_day -eq 'no' } | Sort-Object date | Select-Object -First 1).date
"expiry pilot: $expiryPilot`nnon-expiry pilot: $nonExpiryPilot`nrule: expiry = 2026-09-22 when it passes the gate; non-expiry = earliest-dated non-expiry session that passes the gate" | Set-Content (Join-Path $Out 'pilots.txt') -Encoding utf8
Stamp "pilots: expiry $expiryPilot, non-expiry $nonExpiryPilot"
if (-not $expiryPilot -or -not $nonExpiryPilot) { throw "pilot selection found no eligible expiry / non-expiry session; see coverage-table.md" }

# ---------------------------------------------------------------- research runs
$resultDir = Join-Path $Out 'sessions'
$todo = if ($Stage -eq 'Pilot') { @($expiryPilot, $nonExpiryPilot) } else { @($passed | ForEach-Object { $_.date }) }
$running = @()
foreach ($day in $todo) {
    $marker = Join-Path $resultDir "research-session-$day.build"
    if ((Test-Path $marker) -and ((Get-Content $marker -Raw).Trim() -eq $commit) -and (Test-Path (Join-Path $resultDir "research-session-$day.json"))) {
        Stamp "reuse $day (same commit)"
        continue
    }

    while (@($running | Where-Object { -not $_.Process.HasExited }).Count -ge [Math]::Max(1, $Parallel)) { Start-Sleep -Seconds 5 }
    Stamp "start research $day"
    $running += Invoke-Harness $day 'research' $resultDir
}

foreach ($job in $running) {
    $job.Process.WaitForExit()
    if ($job.Process.ExitCode -eq 0 -and (Test-Path (Join-Path $resultDir "research-session-$($job.Day).json"))) {
        Set-Content -Path (Join-Path $resultDir "research-session-$($job.Day).build") -Value $commit
        Stamp "finished $($job.Day)"
    }
    else {
        $reason = ((Get-Content "$($job.Log).err" -ErrorAction SilentlyContinue) + (Get-Content $job.Log -ErrorAction SilentlyContinue) | Select-Object -Last 2) -join ' | '
        Add-Content -Path (Join-Path $Out 'exclusions.txt') -Value "$($job.Day)`tresearch run failed (exit $($job.Process.ExitCode)): $reason"
        Stamp "FAILED $($job.Day): $reason"
    }
}

# ---------------------------------------------------------------- aggregate
$aggDir = Join-Path $Out ($Stage.ToLowerInvariant() + '-report')
New-Item -ItemType Directory -Force $aggDir | Out-Null
foreach ($day in $todo) { Get-ChildItem $resultDir -Filter "research-*-$day*" | Copy-Item -Destination $aggDir -Force }
& dotnet $repDll $aggDir (Join-Path $Out 'exclusions.txt')
Stamp "done. Report: $aggDir\research-results.md ; per-session CSV: $aggDir\research-per-session.csv ; coverage: $Out\coverage-table.md"
