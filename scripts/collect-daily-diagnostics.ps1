<#
.SYNOPSIS
  Collects one trading day's diagnostic bundle: copies of the four services' log files, a log report and, when databases are named, a database report.

.DESCRIPTION
  Read-only. It copies log files and runs SELECT statements through psql with default_transaction_read_only=on. It writes only inside the output folder.
  It collects no configuration files. Passwords are never taken as a parameter: psql uses its own password file or asks for the password.
  Review the bundle before sharing it.

.EXAMPLE
  .\collect-daily-diagnostics.ps1 -TradeDate 2026-11-30 -LogRoot C:\NiftySignal
.EXAMPLE
  .\collect-daily-diagnostics.ps1 -TradeDate 2026-11-30 -LogRoot C:\NiftySignal -PgUser reader -TickDatabase trading -ObserverDatabase observer -ExecutionDatabase paper
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][datetime]$TradeDate,
    [Parameter(Mandatory = $true)][string]$LogRoot,
    [datetime]$LogDate,                       # the date in the log file names when it differs from the trade date (a replay logs under the day it runs)
    [string]$OutputRoot = ".\diagnostics",
    [string]$Psql = "psql",
    [string]$PgHost = "127.0.0.1",
    [int]$PgPort = 5432,
    [string]$PgUser,
    [string]$TickDatabase,
    [string]$ObserverDatabase,
    [string]$ExecutionDatabase,
    [string]$ExecutionSchema = "pev2"
)

$ErrorActionPreference = "Stop"
if ($ExecutionSchema -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') { throw "ExecutionSchema must be a plain identifier." }

$day = $TradeDate.ToString("yyyy-MM-dd")
if (-not $PSBoundParameters.ContainsKey("LogDate")) { $LogDate = $TradeDate }
$stamp = $LogDate.ToString("yyyyMMdd")
$bundle = Join-Path $OutputRoot ("{0}-{1}" -f $day, (Get-Date -Format "yyyyMMdd-HHmmss"))
$logCopy = Join-Path $bundle "logs"
New-Item -ItemType Directory -Force -Path $logCopy | Out-Null
$report = New-Object System.Collections.Generic.List[string]
$discrepancies = New-Object System.Collections.Generic.List[string]

function Add-Line([string]$text = "") { $report.Add($text) }
function Add-Section([string]$title) { Add-Line; Add-Line "## $title"; Add-Line }

function Add-Counts($table, [string]$none = "none") {
    if ($table.Count -eq 0) { Add-Line $none; return }
    foreach ($e in ($table.GetEnumerator() | Sort-Object -Property @{ Expression = { $_.Value }; Descending = $true }, @{ Expression = { $_.Key } })) {
        Add-Line ("- {0} x  {1}" -f $e.Value, $e.Key)
    }
}

function Step-Count($table, [string]$key) { if ($table.ContainsKey($key)) { $table[$key]++ } else { $table[$key] = 1 } }

# numbers, ids and times vary between otherwise identical messages
function Get-Shape([string]$message) {
    $shape = $message -replace '\d+([.:\-T]\d+)*', '#'
    if ($shape.Length -gt 200) { $shape = $shape.Substring(0, 200) }
    return $shape
}

# ---------------------------------------------------------------------------------------------------------------------
# Log files
# ---------------------------------------------------------------------------------------------------------------------
$files = @(Get-ChildItem -Path $LogRoot -Recurse -File -Filter "niftysignal*$stamp*.log" -ErrorAction SilentlyContinue |
    Where-Object { $_.FullName -notlike (Join-Path (Resolve-Path $OutputRoot).Path '*') })   # never re-collect an earlier bundle

$copies = @()
$index = 0
foreach ($f in $files) {
    $index++
    $target = Join-Path $logCopy $f.Name
    if (Test-Path $target) { $target = Join-Path $logCopy ("{0}-{1}" -f $index, $f.Name) }
    # the services keep today's file open: read it shared
    $in = New-Object System.IO.FileStream($f.FullName, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
    try {
        $out = [System.IO.File]::Create((Join-Path (Resolve-Path $logCopy).Path (Split-Path $target -Leaf)))
        try { $in.CopyTo($out) } finally { $out.Dispose() }
    } finally { $in.Dispose() }
    $copies += [pscustomobject]@{ Source = $f.FullName; Copy = (Resolve-Path $target).Path; Name = $f.Name }
}

function Get-Service-Name([string]$fileName) {
    if ($fileName -like "niftysignal-observer*") { return "Observer" }
    if ($fileName -like "niftysignal-execution*") { return "Execution" }
    if ($fileName -like "niftysignal-dashboard*") { return "Dashboard" }
    return "Host"
}

$levels = @{}
$problems = @{}
$notable = @{}
$entryBlocks = @{}
$notEvaluated = @{}
$decisions = @{}          # "session|bar|strategy" -> last decision line
$outcomes = @{}           # "session|decisionBar|strategy" -> line
$depth = @{}
$depthReasons = @{}
$lagByBar = @{}

$linePattern = [regex]'^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+ [+\-]\d\d:\d\d) \[(\w{3})\] (.*)$'
$decisionPattern = [regex]'^TradeDecision session=(\d+) bar=(\d+) strategy=(\S+) .*? direction=(\S+) category=(\S+) reason=(.*?) detail=.*? orderAttempted=(\S+) .*? entryBlock=(.*?) barBlock='
$lagPattern = [regex]'oldestUnprocessedTickAgeMs=([0-9]+(\.[0-9]+)?)'
$outcomePattern = [regex]'^TradeOutcome session=(\d+) decisionBar=(\d+) resolvedBar=\d+ strategy=(\S+) .*? category=(\S+) reason=(.*?) detail='
$skippedPattern = [regex]'^TradeNotEvaluated session=\d+ bar=\d+ strategy=(\S+) \S+: (.*)$'
$depthPattern = [regex]'^Depth cell unavailable \((\w+)\): session=\d+, bar=\d+, grid=([^,]+), window=([^,]+), family=([^,]+),.*? reason=(.*)$'

function Close-Problem($pending) {
    if ($null -eq $pending) { return }
    $key = "{0} [{1}] {2}" -f $pending.Service, $pending.Level, $pending.Shape
    if ($pending.Exception) { $key = "$key  ||  $($pending.Exception)" }
    if ($problems.ContainsKey($key)) { $problems[$key].Count++; $problems[$key].Last = $pending.Time }
    else { $problems[$key] = [pscustomobject]@{ Count = 1; First = $pending.Time; Last = $pending.Time } }
}

foreach ($c in $copies) {
    $service = Get-Service-Name $c.Name
    if (-not $levels.ContainsKey($service)) { $levels[$service] = @{} }
    $pending = $null
    foreach ($line in [System.IO.File]::ReadLines($c.Copy)) {
        $m = $linePattern.Match($line)
        if (-not $m.Success) {
            # the first line under an error is the exception type and message
            if ($null -ne $pending -and -not $pending.Exception -and $line.Trim().Length -gt 0) { $pending.Exception = Get-Shape $line.Trim() }
            continue
        }

        Close-Problem $pending
        $pending = $null
        $time = $m.Groups[1].Value; $level = $m.Groups[2].Value; $message = $m.Groups[3].Value
        Step-Count $levels[$service] $level
        if ($level -eq "WRN" -or $level -eq "ERR" -or $level -eq "FTL") {
            # decision and depth lines have their own sections
            if (-not $message.StartsWith("TradeNotEvaluated") -and -not $message.StartsWith("Depth cell")) {
                $pending = [pscustomobject]@{ Service = $service; Level = $level; Time = $time; Shape = (Get-Shape $message); Exception = $null }
            }
        }

        if ($message -match '(?i)recover|checkpoint|heartbeat|stale|reconnect|ownership') { Step-Count $notable ("{0} [{1}] {2}" -f $service, $level, (Get-Shape $message)) }

        $d = $decisionPattern.Match($message)
        if ($d.Success) {
            $barKey = "{0}|{1}" -f $d.Groups[1].Value, $d.Groups[2].Value
            $decisions["$barKey|$($d.Groups[3].Value)"] = [pscustomobject]@{
                Strategy = $d.Groups[3].Value; Direction = $d.Groups[4].Value; Category = $d.Groups[5].Value; Reason = $d.Groups[6].Value
                Attempted = $d.Groups[7].Value; Block = $d.Groups[8].Value; Time = $time; Bar = $barKey }
            $lag = $lagPattern.Match($message)
            if ($lag.Success) { $lagByBar[$barKey] = [double]::Parse($lag.Groups[1].Value, [System.Globalization.CultureInfo]::InvariantCulture) }
            continue
        }

        $o = $outcomePattern.Match($message)
        if ($o.Success) {
            $outcomes["$($o.Groups[1].Value)|$($o.Groups[2].Value)|$($o.Groups[3].Value)"] = [pscustomobject]@{ Strategy = $o.Groups[3].Value; Category = $o.Groups[4].Value; Reason = $o.Groups[5].Value }
            continue
        }

        $s = $skippedPattern.Match($message)
        if ($s.Success) { Step-Count $notEvaluated ("{0}: {1}" -f $s.Groups[1].Value, (Get-Shape $s.Groups[2].Value)); continue }

        $x = $depthPattern.Match($message)
        if ($x.Success) {
            Step-Count $depth ("grid={0} window={1} family={2}" -f $x.Groups[2].Value, $x.Groups[3].Value, $x.Groups[4].Value)
            Step-Count $depthReasons ("{0}: {1}" -f $x.Groups[4].Value, (Get-Shape $x.Groups[5].Value))
        }
    }

    Close-Problem $pending
}

Add-Line "# NiftySignal daily diagnostics, trade date $day"
Add-Line ("Generated {0} on {1}. Read-only collection." -f (Get-Date -Format "yyyy-MM-dd HH:mm:ss zzz"), $env:COMPUTERNAME)

Add-Section "Log files"
foreach ($name in @("Host", "Observer", "Execution", "Dashboard")) {
    $mine = @($copies | Where-Object { (Get-Service-Name $_.Name) -eq $name })
    if ($mine.Count -eq 0) { Add-Line "- ${name}: NO LOG FILE for $day under $LogRoot"; $discrepancies.Add("No $name log file dated $stamp."); continue }
    $counts = ($levels[$name].GetEnumerator() | Sort-Object Key | ForEach-Object { "{0}={1}" -f $_.Key, $_.Value }) -join " "
    Add-Line ("- {0}: {1}  ({2})" -f $name, (($mine | ForEach-Object { $_.Source }) -join "; "), $counts)
}

Add-Section "Warnings, errors and exceptions (grouped; # replaces numbers)"
if ($problems.Count -eq 0) { Add-Line "none in the collected files" }
foreach ($e in ($problems.GetEnumerator() | Sort-Object -Property @{ Expression = { $_.Value.Count }; Descending = $true })) {
    Add-Line ("- {0} x  first {1}  last {2}  {3}" -f $e.Value.Count, $e.Value.First, $e.Value.Last, $e.Key)
}
Add-Line
Add-Line "Repeating failures are rate limited in the logs (first three, then every 60th): the recovery line carries the true count."

Add-Section "Recovery, checkpoint, heartbeat, staleness and ownership lines"
Add-Counts $notable

Add-Section "Processing lag (age of the oldest unprocessed tick at each decided bar, ms)"
if ($lagByBar.Count -eq 0) { Add-Line "no decision lines" }
else {
    $sorted = @($lagByBar.Values | Sort-Object)
    function Pick([double]$p) { return $sorted[[Math]::Min($sorted.Count - 1, [int][Math]::Floor($p * ($sorted.Count - 1) + 0.5))] }
    Add-Line ("bars {0}   median {1:0}   p95 {2:0}   p99 {3:0}   max {4:0}" -f $sorted.Count, (Pick 0.5), (Pick 0.95), (Pick 0.99), $sorted[$sorted.Count - 1])
}

Add-Section "Strategy decisions (from the log; one per strategy and bar)"
$strategies = @($decisions.Values | ForEach-Object { $_.Strategy } | Sort-Object -Unique)
if ($strategies.Count -eq 0) { Add-Line "no TradeDecision lines" }
foreach ($name in $strategies) {
    $mine = @($decisions.Values | Where-Object { $_.Strategy -eq $name })
    Add-Line "### $name"
    Add-Line ("Evaluated bars: {0}. Directional (CE or PE): {1}. Orders attempted: {2}." -f $mine.Count,
        @($mine | Where-Object { $_.Direction -eq "CE" -or $_.Direction -eq "PE" }).Count, @($mine | Where-Object { $_.Attempted -eq "True" }).Count)
    $byCategory = @{}
    foreach ($row in $mine) { Step-Count $byCategory ("{0} / {1} / {2}" -f $row.Direction, $row.Category, (Get-Shape $row.Reason)) }
    Add-Line "Direction / category / reason:"
    Add-Counts $byCategory
    $resolved = @{}
    foreach ($row in @($outcomes.Values | Where-Object { $_.Strategy -eq $name })) { Step-Count $resolved ("{0} / {1}" -f $row.Category, (Get-Shape $row.Reason)) }
    Add-Line "Order outcomes:"
    Add-Counts $resolved
    Add-Line
}
Add-Line "A bar spent waiting on a pending entry is one row per bar here, not a new opportunity: count orders and outcomes, not waiting bars."

Add-Section "Entry blocks (decided bars with an entry block, and bars not evaluated)"
foreach ($bar in @($decisions.Values | Where-Object { $_.Block -ne "none" } | Group-Object Bar)) { Step-Count $entryBlocks (Get-Shape $bar.Group[0].Block) }
Add-Line "Bars with an entry block, by reason:"
Add-Counts $entryBlocks
Add-Line "TradeNotEvaluated lines, by strategy and reason:"
Add-Counts $notEvaluated
Add-Line "These are counts of bars. Time spent blocked between bars is not measured here."

Add-Section "Depth cells that became unavailable (episodes, not cells; written only while the Dashboard is computing the view)"
Add-Counts $depth "no depth lines"
Add-Line "Causes:"
Add-Counts $depthReasons

# ---------------------------------------------------------------------------------------------------------------------
# Databases (optional)
# ---------------------------------------------------------------------------------------------------------------------
$dayStart = "timestamptz '$day 00:00:00+05:30'"
$dayEnd = "(timestamptz '$day 00:00:00+05:30' + interval '1 day')"

function Invoke-Query([string]$database, [string]$title, [string]$sql, [switch]$Raw) {
    $sqlFile = Join-Path $bundle "query.sql"
    [System.IO.File]::WriteAllText((Join-Path (Resolve-Path $bundle).Path "query.sql"), $sql)
    $arguments = @("-X", "-h", $PgHost, "-p", "$PgPort", "-d", $database, "-v", "ON_ERROR_STOP=1", "-f", $sqlFile)
    if ($PgUser) { $arguments += @("-U", $PgUser) }
    if ($Raw) { $arguments += @("-A", "-t", "-F", "|") }
    $previousOptions = $env:PGOPTIONS
    $previousPreference = $ErrorActionPreference
    $env:PGOPTIONS = "-c default_transaction_read_only=on"
    $ErrorActionPreference = "Continue"          # Windows PowerShell turns redirected stderr into errors
    try { $result = @(& $Psql @arguments 2>&1 | ForEach-Object { "$_" }); $code = $LASTEXITCODE }
    finally { $env:PGOPTIONS = $previousOptions; $ErrorActionPreference = $previousPreference; Remove-Item $sqlFile -ErrorAction SilentlyContinue }
    if (-not $Raw -or $code -ne 0) {
        Add-Line "### $title"
        Add-Line '```'
        foreach ($r in $result) { Add-Line $r }
        Add-Line '```'
    }
    if ($code -ne 0) { $discrepancies.Add("Query failed ($title, psql exit $code)."); return @() }
    return $result
}

if ($TickDatabase) {
    Add-Section "Ticks (persisted; ticks lost before persistence cannot be counted here)"
    Invoke-Query $TickDatabase "Persisted ticks" @"
SELECT count(*) AS ticks, count(DISTINCT "Token") AS tokens, min("ReceivedAt") AS first_received, max("ReceivedAt") AS last_received
FROM ticks WHERE "ReceivedAt" >= $dayStart AND "ReceivedAt" < $dayEnd;
"@ | Out-Null
    Invoke-Query $TickDatabase "Recorded data gaps" @"
SELECT "StartedAt", "EndedAt", "EndedAt" - "StartedAt" AS duration, "ReconnectAttempts", "Reason", "LastReason"
FROM data_gaps WHERE "StartedAt" >= $dayStart AND "StartedAt" < $dayEnd ORDER BY "StartedAt";
"@ | Out-Null
}

if ($ObserverDatabase) {
    Add-Section "Sessions and bar publication"
    Invoke-Query $ObserverDatabase "Bars per session" @"
SELECT s."Id" AS session, s."BaseBarVolume" AS bar_volume, count(b."BarSeq") AS bars, count(p."BarSeq") AS published,
       count(*) FILTER (WHERE p."Verified") AS verified, count(*) FILTER (WHERE b."BarSeq" IS NOT NULL AND p."BarSeq" IS NULL) AS unpublished,
       min(b."EndAvailableAtUtc") AS first_bar_end, max(b."EndAvailableAtUtc") AS last_bar_end
FROM adaptive_sessions s
LEFT JOIN adaptive_future_bars b ON b."SessionId" = s."Id"
LEFT JOIN adaptive_bar_publications p ON p."SessionId" = b."SessionId" AND p."BarSeq" = b."BarSeq"
WHERE s."TradeDate" = date '$day' GROUP BY s."Id", s."BaseBarVolume" ORDER BY s."Id";
"@ | Out-Null
    Invoke-Query $ObserverDatabase "Publication delay after the bar ended (seconds) and unverified reasons" @"
SELECT b."SessionId" AS session, coalesce(nullif(p."UnverifiedReason", ''), 'verified') AS reason, count(*) AS bars,
       round(percentile_cont(0.5) WITHIN GROUP (ORDER BY extract(epoch FROM p."PublishedAtUtc" - b."EndAvailableAtUtc"))::numeric, 2) AS median_s,
       round(percentile_cont(0.95) WITHIN GROUP (ORDER BY extract(epoch FROM p."PublishedAtUtc" - b."EndAvailableAtUtc"))::numeric, 2) AS p95_s,
       round(max(extract(epoch FROM p."PublishedAtUtc" - b."EndAvailableAtUtc"))::numeric, 2) AS max_s
FROM adaptive_future_bars b
JOIN adaptive_sessions s ON s."Id" = b."SessionId"
JOIN adaptive_bar_publications p ON p."SessionId" = b."SessionId" AND p."BarSeq" = b."BarSeq"
WHERE s."TradeDate" = date '$day' GROUP BY 1, 2 ORDER BY 1, 3 DESC;
"@ | Out-Null
    Invoke-Query $ObserverDatabase "Observer runtime (current state, not a history)" @"
SELECT r."SessionId", r."RuntimeStatus", r."LastHeartbeatUtc", r."LastCompletedBarSeq", r."RecoveryPhase", r."RecoveryFailureCount", r."LastRecoveryStartedUtc", r."LastRecoveryCompletedUtc", r."LastError"
FROM adaptive_observer_runtime r JOIN adaptive_sessions s ON s."Id" = r."SessionId" WHERE s."TradeDate" = date '$day';
"@ | Out-Null
}

if ($ExecutionDatabase) {
    $S = $ExecutionSchema
    $ticksStart = "((extract(epoch FROM $dayStart) * 10000000)::bigint + 621355968000000000)"
    $ticksEnd = "((extract(epoch FROM $dayEnd) * 10000000)::bigint + 621355968000000000)"
    $events = "(SELECT strategy_id, kind, at_utc_ticks, payload_json::jsonb AS p FROM $S.pev2_events WHERE at_utc_ticks >= $ticksStart AND at_utc_ticks < $ticksEnd) e"

    Add-Section "Opportunities, orders, fills and positions"
    Invoke-Query $ExecutionDatabase "Opportunity rows" @"
SELECT strategy_id, stage, category_name, reason, order_result, count(*) AS rows
FROM $S.pev2_opportunities WHERE trade_date = '$day' GROUP BY 1, 2, 3, 4, 5 ORDER BY 1, 2, 6 DESC;
"@ | Out-Null
    Invoke-Query $ExecutionDatabase "Ledger events" "SELECT strategy_id, kind, count(*) AS events FROM $events GROUP BY 1, 2 ORDER BY 1, 2;" | Out-Null
    Invoke-Query $ExecutionDatabase "Strategy results (completed trades; the final exit of a position includes its partial exits and entry fees)" @"
SELECT strategy_id, count(*) AS completed_trades, sum((p->>'GrossPnl')::numeric) AS gross_pnl, sum((p->>'NetPnl')::numeric) AS net_pnl,
       max((p->>'Mfe')::numeric) AS largest_mfe, min((p->>'Mae')::numeric) AS mae_min, max((p->>'Mae')::numeric) AS mae_max
FROM $events WHERE kind = 'ExitFilled' GROUP BY 1 ORDER BY 1;
"@ | Out-Null
    Invoke-Query $ExecutionDatabase "Positions: holding time, share of the 375-minute session, and any still open" @"
WITH entry AS (SELECT strategy_id, p->>'PositionId' AS position_id, at_utc_ticks FROM $events WHERE kind = 'EntryFilled'),
     closed AS (SELECT strategy_id, p->>'PositionId' AS position_id, at_utc_ticks FROM $events WHERE kind = 'ExitFilled')
SELECT n.strategy_id, n.position_id, (c.at_utc_ticks - n.at_utc_ticks) / 10000000.0 AS held_seconds,
       round((c.at_utc_ticks - n.at_utc_ticks) / 10000000.0 / 225.0, 2) AS percent_of_session, CASE WHEN c.position_id IS NULL THEN 'NOT CLOSED' ELSE 'closed' END AS state
FROM entry n LEFT JOIN closed c USING (strategy_id, position_id) ORDER BY 1, n.at_utc_ticks;
"@ | Out-Null
    Invoke-Query $ExecutionDatabase "Unresolved positions, failed liquidations, faults and risk breaches" @"
SELECT strategy_id, kind, p AS event FROM $events WHERE kind IN ('PositionUnresolved', 'LiquidationFailed', 'StrategyFaulted', 'RiskBreached') ORDER BY at_utc_ticks;
"@ | Out-Null

    # reconciliation of the log against the stored rows
    $stored = Invoke-Query $ExecutionDatabase "Reconciliation counts" -Raw -sql @"
SELECT 'decision', strategy_id, count(*) FROM $S.pev2_opportunities WHERE trade_date = '$day' AND stage = 'Decision' GROUP BY 2
UNION ALL SELECT 'outcome', strategy_id, count(*) FROM $S.pev2_opportunities WHERE trade_date = '$day' AND stage = 'Outcome' GROUP BY 2
UNION ALL SELECT 'filledOutcome', strategy_id, count(*) FROM $S.pev2_opportunities WHERE trade_date = '$day' AND stage = 'Outcome' AND category_name = 'OrderFilled' GROUP BY 2
UNION ALL SELECT 'entryFill', strategy_id, count(*) FROM $events WHERE kind = 'EntryFilled' GROUP BY 2;
"@
    $dbCounts = @{}
    foreach ($row in $stored) { $parts = $row -split '\|'; if ($parts.Count -eq 3) { $dbCounts["$($parts[0])|$($parts[1])"] = [int]$parts[2] } }
    $names = @(@($dbCounts.Keys | ForEach-Object { ($_ -split '\|')[1] }) + $strategies | Sort-Object -Unique)
    Add-Line "### Log against database"
    foreach ($name in $names) {
        $logDecisions = @($decisions.Values | Where-Object { $_.Strategy -eq $name }).Count
        $logOutcomes = @($outcomes.Values | Where-Object { $_.Strategy -eq $name }).Count
        $dbDecisions = [int]$dbCounts["decision|$name"]; $dbOutcomes = [int]$dbCounts["outcome|$name"]
        $filled = [int]$dbCounts["filledOutcome|$name"]; $fills = [int]$dbCounts["entryFill|$name"]
        Add-Line ("- {0}: decisions log {1} / db {2}; outcomes log {3} / db {4}; filled outcomes {5} / entry fills {6}" -f $name, $logDecisions, $dbDecisions, $logOutcomes, $dbOutcomes, $filled, $fills)
        if ($logDecisions -ne $dbDecisions) { $discrepancies.Add("${name}: $logDecisions decision lines but $dbDecisions stored decision rows.") }
        if ($logOutcomes -ne $dbOutcomes) { $discrepancies.Add("${name}: $logOutcomes outcome lines but $dbOutcomes stored outcome rows.") }
        if ($filled -ne $fills) { $discrepancies.Add("${name}: $filled filled outcomes but $fills entry fill events.") }
    }
}
else { Add-Section "Database report"; Add-Line "No execution database named: orders, fills, positions, P&L and reconciliation are NOT in this report." }

Add-Section "Discrepancies and missing inputs"
if ($discrepancies.Count -eq 0) { Add-Line "none found by the checks this script makes" } else { foreach ($d in $discrepancies) { Add-Line "- $d" } }

Add-Section "Not covered by this script"
Add-Line "Ticks received before persistence, IV / Delta / Vega endpoint coverage, calculation discrepancies, blocked time between bars and heartbeat history."

$reportPath = Join-Path $bundle "report.md"
$report | Set-Content -Path $reportPath -Encoding UTF8
Compress-Archive -Path (Join-Path $bundle "*") -DestinationPath "$bundle.zip" -Force
Write-Host "Report: $reportPath"
Write-Host "Bundle: $bundle.zip"
Write-Host ("Discrepancies or missing inputs: {0}" -f $discrepancies.Count)
