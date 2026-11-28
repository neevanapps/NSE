<#
.SYNOPSIS
  Runs the full test suite with the PostgreSQL tests enabled against the scratch cluster (127.0.0.1:54340) and lists what is still skipped.

.DESCRIPTION
  The tests create and drop their own databases on the scratch cluster only. -ReplaySource additionally enables the recorded-data Host replay test, which opens the named database read-only.
  Do not run while a market replay is running.
#>
[CmdletBinding()]
param(
    [string]$ReplaySource,
    [string]$PgBin = "C:\Program Files\PostgreSQL\18\bin",
    [string]$PgData = "D:\perf-scratch\pg",
    [string]$Out = "D:\perf-scratch\out"
)

$ErrorActionPreference = "Stop"
$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$pgCtl = Join-Path $PgBin "pg_ctl.exe"
$psql = Join-Path $PgBin "psql.exe"
if (-not (Test-Path (Join-Path $PgData "PG_VERSION"))) { throw "No scratch cluster in $PgData." }
& $pgCtl -D $PgData status | Out-Null
if ($LASTEXITCODE -ne 0) {
    & $pgCtl -D $PgData -o "-h 127.0.0.1 -p 54340" -l "D:\perf-scratch\pg.log" -w start
    if ($LASTEXITCODE -ne 0) { throw "The scratch cluster did not start." }
}

$server = @(& $psql -X -w -h 127.0.0.1 -p 54340 -U postgres -d postgres -At -c "show data_directory" -c "show listen_addresses")
if ($server.Count -ne 2 -or $server[0] -ne ($PgData -replace '\\', '/') -or $server[1] -ne "127.0.0.1") { throw "Unexpected server on port 54340: $($server -join ' | ')" }
$exists = & $psql -X -w -h 127.0.0.1 -p 54340 -U postgres -d postgres -At -c "select 1 from pg_database where datname = 'niftysignal_trading_test'"
if ($exists -ne "1") {
    & $psql -X -w -h 127.0.0.1 -p 54340 -U postgres -d postgres -c "create database niftysignal_trading_test"
    if ($LASTEXITCODE -ne 0) { throw "Could not create the scratch test database." }
}

New-Item -ItemType Directory -Force -Path $Out | Out-Null
$log = Join-Path $Out ("dbtests-{0}.log" -f (Get-Date -Format "yyyyMMdd-HHmmss"))
$names = @("NSE_TRADING_TEST_DB", "NSE_ADAPTIVE_MIGRATION_TEST_DB", "NSE_V2_REPLAY_SOURCE")
try {
    $env:NSE_TRADING_TEST_DB = "Host=127.0.0.1;Port=54340;Database=niftysignal_trading_test;Username=postgres"
    $env:NSE_ADAPTIVE_MIGRATION_TEST_DB = "Host=127.0.0.1;Port=54340;Database=postgres;Username=postgres"
    if ($ReplaySource) { $env:NSE_V2_REPLAY_SOURCE = $ReplaySource }
    $ErrorActionPreference = "Continue"
    dotnet test (Join-Path $repo "NiftySignal.Tests") -c Release --logger "console;verbosity=normal" 2>&1 | ForEach-Object { "$_" } | Set-Content -Path $log -Encoding UTF8
    $code = $LASTEXITCODE
    $ErrorActionPreference = "Stop"
}
finally { foreach ($n in $names) { Remove-Item "Env:\$n" -ErrorAction SilentlyContinue } }

Write-Host "--- failed and skipped"
Select-String -Path $log -Pattern '^\s+(Failed|Skipped) NiftySignal' | ForEach-Object { $_.Line.Trim() }
Write-Host "--- summary"
Select-String -Path $log -Pattern 'Total tests|^\s+(Passed|Failed|Skipped):|Passed!|Failed!' | ForEach-Object { $_.Line.Trim() }
Write-Host "Log: $log  (exit code $code)"
