<#
.SYNOPSIS
  Reduced-scope market replay on the scratch PostgreSQL cluster (127.0.0.1:54340). Run each action in its own PowerShell window where stated.

.DESCRIPTION
  build      builds the replay tool and the Dashboard
  prepare    copies one recorded day from the read-only source into the scratch cluster (once per day; the source password comes from pgpass.conf)
  run        runs the replay at 1x: feeder, Observer, Execution. Ctrl+C stops it
  dashboard  starts the Dashboard against the replay databases (own window). Ctrl+C stops it
  preserve   copies the finished run (database dumps, logs, reports, SHA-256 manifest) into <Out>\replay-evidence; stop the replay first.
             prepare and run (without -Resume) refuse to replace a run that has not been preserved
  analyze    after (or during) a run: checks IV / Delta / Vega against the stored strike rows and counts depth coverage causes; writes a report (read-only)
  diagnose   session manifest (source against the staged history), session-open Greeks and paper entries against the ticks; read-only; needs the source password
  stop-db    stops the scratch cluster
  Nothing here writes to the source database, contacts the VM or the broker, or sends a Telegram message.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateSet("build", "prepare", "run", "dashboard", "preserve", "analyze", "diagnose", "stop-db")][string]$Action,
    [string]$Day = "2026-11-23",
    [string]$Start = "09:14:00",
    [string]$End = "15:35:30",
    [switch]$Resume,
    [string]$Source = "Host=localhost;Port=5432;Database=niftysignal_vm_copy;Username=research_ro",
    [string]$PgBin = "C:\Program Files\PostgreSQL\18\bin",
    [string]$PgData = "D:\perf-scratch\pg",
    [string]$Out = "D:\perf-scratch\out",
    # preserve / analyze / diagnose only: a replay tool built into another folder, so that nothing a running replay holds is rebuilt
    [string]$ToolDll = ""
)

$ErrorActionPreference = "Stop"
$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$scratch = "Host=127.0.0.1;Port=54340;Username=postgres"
$pgCtl = Join-Path $PgBin "pg_ctl.exe"

function Start-Scratch {
    if (-not (Test-Path (Join-Path $PgData "PG_VERSION"))) { throw "No scratch cluster in $PgData (see docs\NSE_OWNER_BENCHMARK_PROCEDURE.md section 3.3)." }
    & $pgCtl -D $PgData status | Out-Null
    if ($LASTEXITCODE -ne 0) {
        & $pgCtl -D $PgData -o "-h 127.0.0.1 -p 54340" -l "D:\perf-scratch\pg.log" -w start
        if ($LASTEXITCODE -ne 0) { throw "The scratch cluster did not start." }
    }
}

function Invoke-Tool([string]$stage) {
    Start-Scratch
    $names = @("ADAPTIVE_PERF_SOURCE", "ADAPTIVE_PERF_ADMIN", "ADAPTIVE_PERF_OUT", "ADAPTIVE_PERF_STAGES", "ADAPTIVE_REPLAY_DAY", "ADAPTIVE_REPLAY_START_IST", "ADAPTIVE_REPLAY_END_IST", "ADAPTIVE_REPLAY_RESUME", "ADAPTIVE_REPLAY_REPO", "ADAPTIVE_REPLAY_PGBIN", "ADAPTIVE_REPLAY_PGLOG")
    try {
        $env:ADAPTIVE_PERF_SOURCE = $Source
        $env:ADAPTIVE_PERF_ADMIN = "$scratch;Database=postgres"
        $env:ADAPTIVE_PERF_OUT = $Out
        $env:ADAPTIVE_PERF_STAGES = $stage
        $env:ADAPTIVE_REPLAY_DAY = $Day
        $env:ADAPTIVE_REPLAY_START_IST = $Start
        $env:ADAPTIVE_REPLAY_END_IST = $End
        $env:ADAPTIVE_REPLAY_RESUME = $(if ($Resume) { "1" } else { "0" })
        $env:ADAPTIVE_REPLAY_REPO = $repo
        $env:ADAPTIVE_REPLAY_PGBIN = $PgBin
        $env:ADAPTIVE_REPLAY_PGLOG = "D:\perf-scratch\pg.log"
        if ($ToolDll) {
            if ($stage -notin @("replay-preserve", "replay-analyze", "replay-diagnose")) { throw "-ToolDll is only for preserve, analyze and diagnose." }
            if (-not (Test-Path $ToolDll)) { throw "$ToolDll does not exist." }
            dotnet $ToolDll
        }
        else { dotnet run -c Release --no-build --project (Join-Path $repo "tools\AdaptiveLivePerformance") }
        if ($LASTEXITCODE -ne 0) { throw "The replay tool ended with exit code $LASTEXITCODE." }
    }
    finally { foreach ($n in $names) { Remove-Item "Env:\$n" -ErrorAction SilentlyContinue } }
}

switch ($Action) {
    "build" {
        dotnet build (Join-Path $repo "tools\AdaptiveLivePerformance") -c Release
        if ($LASTEXITCODE -ne 0) { throw "Build failed." }
        dotnet build (Join-Path $repo "NiftySignal.Dashboard") -c Release
        if ($LASTEXITCODE -ne 0) { throw "Build failed." }
    }
    "prepare" { Invoke-Tool "replay-prepare" }
    "preserve" { Invoke-Tool "replay-preserve" }
    "analyze" { Invoke-Tool "replay-analyze" }
    "diagnose" { Invoke-Tool "replay-diagnose" }
    "run" {
        if ($Resume -and -not $PSBoundParameters.ContainsKey("Start")) { throw "-Resume needs -Start (the simulated time at which the processes come back)." }
        Invoke-Tool "replay"
    }
    "dashboard" {
        # a local settings file overrides the settings below and could point at a real database or Telegram
        $local = Join-Path $repo "NiftySignal.Dashboard\appsettings.Local.json"
        if (Test-Path $local) { throw "$local exists. Move it away before starting the replay Dashboard." }
        Start-Scratch
        $count = & (Join-Path $PgBin "psql.exe") -X -w -h 127.0.0.1 -p 54340 -U postgres -d postgres -Atc "SELECT count(*) FROM pg_database WHERE datname IN ('replay_trading', 'replay_ledger', 'niftysignal_adaptive_observer')"
        if ($LASTEXITCODE -ne 0 -or "$count".Trim() -ne "3") { throw "The replay databases are not ready. Run -Action prepare first and wait for PREPARED." }
        $secure = Read-Host "Choose a password for this replay Dashboard (user admin)" -AsSecureString
        $plain = (New-Object System.Net.NetworkCredential("", $secure)).Password
        if ($plain.Length -eq 0) { throw "An empty password is not accepted." }
        $sha = [System.Security.Cryptography.SHA256]::Create()
        $hash = (($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($plain))) | ForEach-Object { $_.ToString("x2") }) -join ""
        $plain = $null
        $settings = @{
            # replay mode: simulated market time, session selector, banner; the Dashboard refuses to start unless the settings below isolate it
            "Replay__Enabled"                      = "true"
            "ConnectionStrings__NiftySignalDb"     = "$scratch;Database=replay_trading"
            "ConnectionStrings__TradingPaperLive"  = "$scratch;Database=replay_ledger"
            "DashboardAuth__PasswordSha256"        = $hash
            "ObserverHealth__Telegram"             = "false"
            "ExecutionHealth__Telegram"            = "false"
            "AdaptiveScreenshots__Enabled"         = "false"
            "AgentFeed__JsonlEnabled"              = "false"
        }
        try {
            foreach ($key in $settings.Keys) { Set-Item "Env:\$key" $settings[$key] }
            Write-Host "Dashboard: http://localhost:5210  (the replay prints the pinned-view link)"
            dotnet run -c Release --no-build --launch-profile http --project (Join-Path $repo "NiftySignal.Dashboard")
        }
        finally { foreach ($key in $settings.Keys) { Remove-Item "Env:\$key" -ErrorAction SilentlyContinue } }
    }
    "stop-db" { & $pgCtl -D $PgData stop }
}
