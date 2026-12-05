<#
Independent recomputation of sampled metric values from the RAW tick rows for the pilot sessions chosen by research-run.ps1 (artifacts\research\pilots.txt).
READ-ONLY against the tick database; writes only into <Out>\verify. NSE_RECORDED_SOURCE must already be set; this script never prints or stores it.
Each session takes about as long as one research run (it replays the session once).
  .\scripts\research-verify.ps1 -Out artifacts\research
#>
param([string]$Out = 'artifacts\research')
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
Set-Location $repo
if (-not $env:NSE_RECORDED_SOURCE) { throw 'NSE_RECORDED_SOURCE is not set (read-only tick database).' }
$Out = (Resolve-Path $Out).Path
$pilots = Get-Content (Join-Path $Out 'pilots.txt') | Where-Object { $_ -match '^(expiry|non-expiry) pilot: (\d{4}-\d{2}-\d{2})' } | ForEach-Object { $Matches[2] }
if ($pilots.Count -ne 2) { throw 'pilots.txt does not name two pilot sessions.' }
$commit = (git rev-parse HEAD).Trim()
Write-Host "commit $commit; verifying $($pilots -join ', ')"
dotnet build tools\TradingRunDiff -c Release -v q | Out-Null
$runDll = Join-Path $repo 'tools\TradingRunDiff\bin\Release\net10.0\TradingRunDiff.dll'
$dir = Join-Path $Out 'verify'
New-Item -ItemType Directory -Force $dir | Out-Null
foreach ($day in $pilots) {
    $env:NSE_RUN_DAY = $day
    $env:NSE_RUN_MODE = 'verify'
    $env:NSE_OUT = $dir
    Write-Host ("[{0:HH:mm:ss}] verify {1}" -f (Get-Date), $day)
    $p = Start-Process -FilePath dotnet -ArgumentList @($runDll) -NoNewWindow -PassThru -RedirectStandardOutput (Join-Path $dir "verify-log-$day.txt") -RedirectStandardError (Join-Path $dir "verify-log-$day.txt.err")
    $null = $p.Handle
    $p.WaitForExit()
    Write-Host ("[{0:HH:mm:ss}] {1}: exit code {2} (0 = every recomputed value matched, 1 = at least one mismatch, other = error)" -f (Get-Date), $day, $p.ExitCode)
}
