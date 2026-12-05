<#
 Historical tick database readiness (READ-ONLY, one authorized session at a time). Windows PowerShell 5.1 compatible.
 Run outside market hours, on the research cluster only (localhost:5432, database niftysignal_vm_copy), never on the production cluster (5433).
 Credentials: the password is read by psql itself from your PGPASSWORD environment variable or pgpass. This script never reads, prints, stores or requests it.
 Only the 15 manifest development dates may be queried for content (a sealed, reserved or unauthorized date is refused before anything runs).
 Resume: a report counts as done only if it is COMPLETE (all sections plus the final 'end' row). A report is written to <name>.partial and renamed to its final name only after psql
 exited 0 and the content validated. An existing final file that fails validation (left by an older version or a failure) is renamed to *.invalid-<time> and the session is re-run.
 Output: one CSV-like text file per date (counts and flags, no tick values).
#>
param(
    [string] $Out = 'D:\Projects\Research-data\nifty_research_v1\dev\readiness',
    [string] $Psql = 'C:\Program Files\PostgreSQL\18\bin\psql.exe',
    [string] $DbHost = '127.0.0.1',
    [int] $Port = 5432,
    [string] $Database = 'niftysignal_vm_copy',
    [string] $User = 'postgres',
    [string[]] $Dates = @('2026-09-10','2026-09-11','2026-09-15','2026-09-16','2026-09-17','2026-09-18','2026-09-21','2026-09-22','2026-09-23','2026-09-24','2026-09-25','2026-09-28','2026-09-29','2026-09-30','2026-10-01'),
    [string] $SqlFile = (Join-Path $PSScriptRoot 'session_readiness.sql')
)
$ErrorActionPreference = 'Stop'
$Dates = @($Dates | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })   # -File passes a comma list as one string

$authorized = @('2026-09-10','2026-09-11','2026-09-15','2026-09-16','2026-09-17','2026-09-18','2026-09-21','2026-09-22','2026-09-23','2026-09-24','2026-09-25','2026-09-28','2026-09-29','2026-09-30','2026-10-01')
$requiredSections = @('master','instruments','ticks','depth','changes','volume','gaps','greek','end')

function Test-ReadinessReport([string] $Path) {
    # complete = header, every section present, and the final end row
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    $lines = @(Get-Content -LiteralPath $Path)
    if ($lines.Count -lt 10) { return $false }
    if ($lines[0] -ne 'sec,cls,metric,val') { return $false }
    $sections = @($lines | Select-Object -Skip 1 | ForEach-Object { ($_ -split ',')[0] } | Sort-Object -Unique)
    foreach ($s in $requiredSections) { if ($sections -notcontains $s) { return $false } }
    return ($lines[$lines.Count - 1] -eq 'end,,complete,1')
}

function Invoke-Psql([string[]] $PsqlArgs, [string] $StdOut, [string] $StdErr) {
    $quoted = ($PsqlArgs | ForEach-Object { if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ } }) -join ' '
    $p = Start-Process -FilePath $Psql -ArgumentList $quoted -NoNewWindow -Wait -PassThru -RedirectStandardOutput $StdOut -RedirectStandardError $StdErr
    return $p.ExitCode
}

if ($Port -eq 5433) { throw 'Refusing port 5433 (production cluster).' }
if ($env:PGPORT -eq '5433') { throw 'Refusing PGPORT 5433 (production cluster).' }
if ($DbHost -notin '127.0.0.1','localhost') { throw 'Only the local research cluster is allowed.' }
foreach ($d in $Dates) { if ($authorized -notcontains $d) { throw "$d is not one of the 15 authorized development sessions; nothing was queried." } }
$now = Get-Date
if ($now.DayOfWeek -notin 'Saturday','Sunday' -and $now.Hour -ge 9 -and $now.Hour -lt 16) { throw 'Market hours: run after 15:45 IST or on a weekend.' }
if (-not (Test-Path -LiteralPath $SqlFile)) { throw "SQL file not found: $SqlFile" }
New-Item -ItemType Directory -Force $Out | Out-Null

$common = @('-w', '-h', $DbHost, '-p', "$Port", '-U', $User, '-d', $Database, '-X', '-q', '-v', 'ON_ERROR_STOP=1', '-P', 'pager=off')

# fail fast on authentication or connection problems before touching any report
$probeOut = Join-Path $Out '.probe.out'; $probeErr = Join-Path $Out '.probe.err'
$code = Invoke-Psql ($common + @('-A', '-t', '-c', 'SELECT 1')) $probeOut $probeErr
if ($code -ne 0) { Write-Host (Get-Content -LiteralPath $probeErr -Raw); Remove-Item $probeOut, $probeErr -ErrorAction SilentlyContinue; throw "Connection check failed (psql exit $code). No report was written or changed." }
Remove-Item $probeOut, $probeErr -ErrorAction SilentlyContinue

$failed = @()
foreach ($d in $Dates) {
    $final = Join-Path $Out "readiness_$d.txt"
    $part = "$final.partial"
    $err = "$final.err"
    if (Test-Path -LiteralPath $final) {
        if (Test-ReadinessReport $final) { Write-Host "$d complete, kept"; continue }
        $bad = "$final.invalid-" + (Get-Date -Format 'yyyyMMddHHmmss')
        Move-Item -LiteralPath $final -Destination $bad
        Write-Host "${d}: existing report was incomplete; invalidated as $(Split-Path $bad -Leaf)"
    }
    foreach ($f in $part, $err) { if (Test-Path -LiteralPath $f) { Remove-Item -LiteralPath $f -Force } }
    Write-Host "== $d"
    $code = Invoke-Psql ($common + @('--csv', '-v', "day=$d", '-f', $SqlFile)) $part $err
    if ($code -ne 0) {
        Write-Host ("psql failed for ${d} (exit $code): " + ((Get-Content -LiteralPath $err -ErrorAction SilentlyContinue | Select-Object -First 3) -join ' | '))
        if (Test-Path -LiteralPath $part) { Remove-Item -LiteralPath $part -Force }
        $failed += $d
        if ($code -eq 2) { throw 'Connection or authentication failed; stopping. Completed reports are kept; re-run to resume.' }
        continue
    }
    if (-not (Test-ReadinessReport $part)) {
        Write-Host "${d}: the report is incomplete or malformed; not accepted (kept as .partial for inspection)"
        $failed += $d
        continue
    }
    if (Test-Path -LiteralPath $err) { Remove-Item -LiteralPath $err -Force }
    Move-Item -LiteralPath $part -Destination $final
    Write-Host "$d done"
}
if ($failed.Count -gt 0) { throw ('Failed or incomplete: ' + ($failed -join ', ') + '. Completed reports are kept; re-run to resume.') }
Write-Host 'All 15 reports complete.'
