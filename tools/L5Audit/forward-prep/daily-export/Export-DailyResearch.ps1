<#
  Daily post-market research export. FOR REVIEW - not yet executed.

  Run it yourself, after the close, in Windows PowerShell:
      .\Export-DailyResearch.ps1 -TradeDate 2026-12-02

  What it does: three read-only psql sessions (production cluster, port 5433), one REPEATABLE READ READ ONLY transaction per database,
  date-bounded queries on indexed columns, plus a redacted extract of health lines from the service logs. It needs no NiftySignal service.
  It never writes to a database, never reads application settings, and never overwrites an existing export.
  psql asks for the password itself (or uses your own pgpass file); this script neither takes nor stores one.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('^\d{4}-\d{2}-\d{2}$')][string]$TradeDate,
    [string]$OutputRoot = 'D:\NiftySignal\research\daily',
    [string]$LogRoot = 'D:\NiftySignal\app',
    [string]$Psql = 'C:\Program Files\PostgreSQL\18\bin\psql.exe',
    [int]$Port = 5433
)
$ErrorActionPreference = 'Stop'
$ScriptVersion = 'daily-export-1'
$inv = [Globalization.CultureInfo]::InvariantCulture
$day = [datetime]::ParseExact($TradeDate, 'yyyy-MM-dd', $inv)
$now = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([DateTimeOffset]::UtcNow, 'India Standard Time')

# ---- guards: outside market hours, a finished date, no overwrite ----------------------------------------------------------------
if ($now.DayOfWeek -notin 'Saturday', 'Sunday' -and $now.TimeOfDay -ge [TimeSpan]'09:00' -and $now.TimeOfDay -lt [TimeSpan]'15:45') {
    throw "Market hours ($($now.ToString('HH:mm')) IST). Run after 15:45."
}
if ($day.Date -gt $now.Date -or ($day.Date -eq $now.Date -and $now.TimeOfDay -lt [TimeSpan]'15:45')) { throw "Session $TradeDate has not finished." }
$final = Join-Path $OutputRoot $TradeDate
$work = "$final.partial"
if (Test-Path $final) { throw "An export already exists: $final (never overwritten; move it yourself if it must be repeated)." }
if (Test-Path $work) { throw "A partial export exists: $work. Inspect and remove it yourself before running again." }
if (-not (Test-Path $Psql)) { throw "psql not found: $Psql" }
$free = (Get-PSDrive -Name ([IO.Path]::GetPathRoot($OutputRoot).Substring(0, 1))).Free
if ($free -lt 2GB) { throw "Less than 2 GB free on the output drive." }
New-Item -ItemType Directory -Force $work | Out-Null

# session bounds in UTC (09:00-15:45 IST) used by every tick query, so they stay on the time indexes
$fromUtc = $day.AddHours(3).AddMinutes(30).ToString('yyyy-MM-dd HH:mm:ss+00', $inv)
$toUtc = $day.AddHours(10).AddMinutes(15).ToString('yyyy-MM-dd HH:mm:ss+00', $inv)
$openUtc = $day.AddHours(3).AddMinutes(45).ToString('yyyy-MM-dd HH:mm:ss+00', $inv)     # 09:15 IST
$closeUtc = $day.AddHours(10).ToString('yyyy-MM-dd HH:mm:ss+00', $inv)                  # 15:30 IST
$ticksFrom = [DateTimeOffset]::new($day.Date, [TimeSpan]::FromHours(5.5)).UtcTicks
$ticksTo = $ticksFrom + [TimeSpan]::FromDays(1).Ticks

function Copy-Query([string]$file, [string]$query) { "\copy ($($query -replace '\s+', ' ')) TO '$file' CSV HEADER" }

function Invoke-Export([string]$database, [string[]]$lines) {
    $sql = Join-Path $work "_$database.sql"
    @('\set ON_ERROR_STOP on', 'BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;',
      "SELECT 'read_only=' || current_setting('transaction_read_only') AS check;") + $lines + 'COMMIT;' | Set-Content -Path $sql -Encoding ASCII
    Push-Location $work
    try {
        & $Psql -X -q -h 127.0.0.1 -p $Port -U postgres -d $database -v ON_ERROR_STOP=1 -f $sql
        if ($LASTEXITCODE -ne 0) { throw "psql failed for $database (exit $LASTEXITCODE). The partial folder is left for inspection: $work" }
    }
    finally { Pop-Location }
}

$env:PGOPTIONS = '-c default_transaction_read_only=on -c statement_timeout=180000 -c lock_timeout=2000 -c idle_in_transaction_session_timeout=60000'
$env:PGCLIENTENCODING = 'UTF8'
try {
    # ---- Observer database: everything keyed by (SessionId, BarSeq) ------------------------------------------------------------
    $sessions = "SELECT `"Id`" FROM adaptive_sessions WHERE `"TradeDate`"='$TradeDate' AND `"ModelVersion`"='adaptive-fixed13650-v1'"
    $observer = @(Copy-Query 'adaptive_sessions.csv' "SELECT * FROM adaptive_sessions WHERE `"TradeDate`"='$TradeDate' ORDER BY `"Id`"")
    foreach ($t in 'adaptive_future_bars', 'adaptive_bar_publications', 'adaptive_bar_close_atm', 'adaptive_option_band_bars',
        'adaptive_option_strike_bars', 'adaptive_strike_attestation', 'adaptive_futures_supplemental_bars', 'adaptive_options_supplemental_bars',
        'adaptive_session_supplemental', 'adaptive_futures_depth5_bars', 'adaptive_options_depth5_bars', 'adaptive_options_depth5_attestation',
        'adaptive_projection_health', 'adaptive_observer_runtime') {
        $order = switch ($t) { 'adaptive_session_supplemental' { '"SessionId"' } 'adaptive_observer_runtime' { '"SessionId"' } default { '"SessionId","BarSeq"' } }
        $observer += Copy-Query "$t.csv" "SELECT * FROM $t WHERE `"SessionId`" IN ($sessions) ORDER BY $order"
    }
    Invoke-Export 'niftysignal_adaptive_observer' $observer

    # the session identity drives the market-data queries
    $session = @(Import-Csv (Join-Path $work 'adaptive_sessions.csv') | Where-Object { $_.ModelVersion -eq 'adaptive-fixed13650-v1' })
    if ($session.Count -ne 1) { throw "Expected exactly one Fixed13650 session for $TradeDate, found $($session.Count)." }
    $session = $session[0]
    $future = $session.FutureToken
    if ($future -notmatch '^\d+$') { throw 'Unexpected future token.' }
    $tokens = @($future) + @((ConvertFrom-Json $session.OptionUniverseJson) | ForEach-Object { $_.Token })
    if ($tokens | Where-Object { $_ -notmatch '^\d+$' }) { throw 'Unexpected instrument token.' }
    $inList = ($tokens | ForEach-Object { "'$_'" }) -join ','

    # ---- Paper trading database (schema pev2) -----------------------------------------------------------------------------------
    $sid = [long]$session.Id
    Invoke-Export 'niftysignal_trading' @(
        (Copy-Query 'pev2_events.csv' "SELECT * FROM pev2.pev2_events WHERE at_utc_ticks >= $ticksFrom AND at_utc_ticks < $ticksTo ORDER BY at_utc_ticks, event_id"),
        (Copy-Query 'pev2_opportunities.csv' "SELECT * FROM pev2.pev2_opportunities WHERE trade_date = '$TradeDate' ORDER BY strategy_id, bar_seq, opportunity_id"),
        (Copy-Query 'pev2_execution_journal.csv' "SELECT * FROM pev2.pev2_execution_journal WHERE trade_date = '$TradeDate' ORDER BY id"),
        (Copy-Query 'pev2_gaps.csv' "SELECT * FROM pev2.pev2_gaps WHERE session_id = $sid ORDER BY from_bar_seq"),
        (Copy-Query 'pev2_strategy_configs.csv' "SELECT * FROM pev2.pev2_strategy_configs WHERE config_hash IN (SELECT DISTINCT config_hash FROM pev2.pev2_opportunities WHERE trade_date = '$TradeDate') ORDER BY strategy_id, version")
    )

    # ---- Market data database: instruments, the future's trade columns, receive gaps, per-minute counts. No raw option ticks. ------
    $universe = "`"Token`" IN ($inList) AND `"ExchangeTimestamp`" >= '$fromUtc' AND `"ExchangeTimestamp`" < '$toUtc'"
    $gapSql = {
        param($scope, $filter, $seconds)
        "SELECT '$scope' AS scope, previous AS gap_from, received AS gap_to, round(extract(epoch FROM received - previous)::numeric, 3) AS gap_s FROM (SELECT `"ReceivedAt`" AS received, lag(`"ReceivedAt`") OVER (ORDER BY `"ReceivedAt`") AS previous FROM ticks WHERE $filter AND `"ReceivedAt`" >= '$openUtc' AND `"ReceivedAt`" < '$closeUtc') g WHERE received - previous > interval '$seconds seconds'"
    }
    $allGaps = & $gapSql 'all_tokens' $universe 2
    $futGaps = & $gapSql 'future' "`"Token`" = '$future' AND `"ExchangeTimestamp`" >= '$fromUtc' AND `"ExchangeTimestamp`" < '$toUtc'" 3
    Invoke-Export 'niftysignal' @(
        (Copy-Query 'instruments.csv' "SELECT * FROM instruments WHERE `"AsOfDate`" = '$TradeDate' ORDER BY `"Token`""),
        (Copy-Query 'future_ticks.csv' "SELECT `"Id`",`"Token`",`"ExchangeTimestamp`",`"ReceivedAt`",`"LastPrice`",`"Volume`",`"OpenInterest`",bid1_price,bid1_qty,ask1_price,ask1_qty FROM ticks WHERE `"Token`" = '$future' AND `"ExchangeTimestamp`" >= '$fromUtc' AND `"ExchangeTimestamp`" < '$toUtc' ORDER BY `"Id`""),
        (Copy-Query 'receive_gaps.csv' "$allGaps UNION ALL $futGaps ORDER BY 1, 2"),
        (Copy-Query 'token_minutes.csv' "SELECT `"Token`", date_trunc('minute', `"ReceivedAt`") AS minute_utc, count(*) AS rows, min(`"ReceivedAt`") AS first_received, max(`"ReceivedAt`") AS last_received FROM ticks WHERE $universe GROUP BY 1, 2 ORDER BY 1, 2")
    )
}
finally { Remove-Item Env:PGOPTIONS, Env:PGCLIENTENCODING -ErrorAction SilentlyContinue }
Remove-Item (Join-Path $work '_*.sql')

# ---- operational-health lines from the service logs (allow-list, then redaction) ---------------------------------------------------
$keep = 'Build identity|Starting NiftySignal|Application is shutting down|ownership|recovery|FlatTrade feed session failed|Reconnecting to FlatTrade|WebSocket connected|egress verification|Ingestion diagnostic|Ingestion monitoring|Observer diagnostic|Paper entries are blocked|Execution alert|Execution diagnostic|health "|Skipping bar|cannot be assembled|TradeNotEvaluated|Late'
$stamp = $day.ToString('yyyyMMdd')
$health = foreach ($f in Get-ChildItem (Join-Path $LogRoot '*\logs\*') -Filter "*$stamp.log" -File) {
    $service = $f.Directory.Parent.Name
    $stream = [IO.File]::Open($f.FullName, 'Open', 'Read', 'ReadWrite, Delete')
    $reader = [IO.StreamReader]::new($stream)
    try {
        while ($null -ne ($line = $reader.ReadLine())) {
            if ($line -notmatch '^(?<at>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}) \+05:30 \[(?<level>\w{3})\] (?<message>.*)$') { continue }
            $at = $Matches.at; $level = $Matches.level; $message = $Matches.message
            if ($message -notmatch $keep) { continue }
            # secrets and addresses never leave the machine: URLs, key=value secrets, bot tokens, IP addresses, long opaque strings
            $message = $message -replace '\w+://\S+', '<url>' `
                -replace '(?i)(password|pwd|token|apikey|api_key|secret|jkey|authorization)\s*[=:]\s*[^\s,;}]+', '$1=<redacted>' `
                -replace '\d{6,}:[A-Za-z0-9_-]{20,}', '<redacted>' `
                -replace '\b(\d{1,3}\.){3}\d{1,3}\b', '<ip>' `
                -replace '(?<![\w:])([0-9a-fA-F]{1,4}:){2,}:?[0-9a-fA-F:]*[0-9a-fA-F]{1,4}', '<ip>' `
                -replace '[A-Za-z0-9+/_-]{80,}', '<redacted>'
            if ($message.Length -gt 400) { $message = $message.Substring(0, 400) }
            [pscustomobject]@{ at_ist = $at; service = $service; level = $level; message = $message }
        }
    }
    finally { $reader.Dispose() }
}
if ($health) { $health | Sort-Object at_ist | Export-Csv (Join-Path $work 'health_log_lines.csv') -NoTypeInformation -Encoding UTF8 }

# ---- manifest: rows, hashes, completeness, session grade ---------------------------------------------------------------------------
$files = @{}
$list = foreach ($f in Get-ChildItem $work -Filter *.csv | Sort-Object Name) {
    $rows = @(Import-Csv $f.FullName)
    $files[$f.Name] = $rows.Count
    if ($f.Name -notin 'adaptive_future_bars.csv', 'receive_gaps.csv', 'adaptive_bar_publications.csv', 'adaptive_bar_close_atm.csv', 'pev2_events.csv') { $rows = $null }
    [ordered]@{ file = $f.Name; rows = $files[$f.Name]; bytes = $f.Length; sha256 = (Get-FileHash $f.FullName -Algorithm SHA256).Hash.ToLowerInvariant() }
}
function Rows($name) { if ($files.ContainsKey($name)) { @(Import-Csv (Join-Path $work $name)) } else { @() } }
$bars = Rows 'adaptive_future_bars.csv' | Where-Object { $_.SessionId -eq $session.Id }
$n = @($bars).Count
$contracts = $tokens.Count - 1
$checks = [ordered]@{}
function Expect($name, $actual, $expected) { $checks[$name] = [ordered]@{ actual = $actual; expected = $expected; ok = ($actual -eq $expected) } }
$seq = @($bars | ForEach-Object { [int]$_.BarSeq } | Sort-Object)
Expect 'bars_present' ($n -gt 0) $true
Expect 'bar_sequence_contiguous' (($n -gt 0) -and $seq[0] -eq 1 -and $seq[-1] -eq $n) $true
function CountOf($file) { @(Rows $file | Where-Object { $_.SessionId -eq $session.Id }).Count }
Expect 'publication_rows' (CountOf 'adaptive_bar_publications.csv') $n
Expect 'publications_verified' (@(Rows 'adaptive_bar_publications.csv' | Where-Object { $_.SessionId -eq $session.Id -and $_.Verified -in 't', 'true' }).Count) $n
Expect 'atm_rows' (CountOf 'adaptive_bar_close_atm.csv') $n
Expect 'futures_depth5_rows' (CountOf 'adaptive_futures_depth5_bars.csv') $n
Expect 'futures_supplemental_rows' (CountOf 'adaptive_futures_supplemental_bars.csv') $n
Expect 'option_strike_rows' (CountOf 'adaptive_option_strike_bars.csv') ($n * $contracts)
Expect 'option_depth5_rows' (CountOf 'adaptive_options_depth5_bars.csv') ($n * $contracts)
Expect 'option_depth5_attested_bars' (CountOf 'adaptive_options_depth5_attestation.csv') $n
Expect 'future_ticks_present' ($files['future_ticks.csv'] -gt 0) $true
Expect 'paper_decisions_present' ($files['pev2_opportunities.csv'] -gt 0) $true
# open paper quantity at the end of the day: filled entries minus filled exits
$open = 0
foreach ($e in Rows 'pev2_events.csv') {
    if ($e.kind -notin 'EntryFilled', 'ExitFilled', 'PartialExitFilled') { continue }
    $q = [int](($e.payload_json | ConvertFrom-Json).Quantity)
    if ($e.kind -eq 'EntryFilled') { $open += $q } else { $open -= $q }
}
Expect 'paper_open_quantity_at_end' $open 0
$gaps = @(Rows 'receive_gaps.csv' | Where-Object { [double]::Parse($_.gap_s, $inv) -gt 5 })
$outages = @($gaps | Where-Object { [double]::Parse($_.gap_s, $inv) -gt 60 })
$atmMissing = @(Rows 'adaptive_bar_close_atm.csv' | Where-Object { $_.SessionId -eq $session.Id -and -not $_.AtmStrike }).Count
$last = if ($n) { [DateTimeOffset]::Parse(($bars | Sort-Object { [int]$_.BarSeq } | Select-Object -Last 1).EndAvailableAtUtc, $inv).ToOffset([TimeSpan]::FromHours(5.5)).ToString('HH:mm:ss') } else { '' }
Expect 'last_bar_ends_after_1520' ($last -ge '15:20:00') $true
$failed = @($checks.Keys | Where-Object { -not $checks[$_].ok })
$grade = if ($failed.Count) { 'incomplete' } elseif ($outages.Count) { 'degraded_outage' } elseif ($gaps.Count) { 'degraded_short_gaps' } else { 'complete' }
$manifest = [ordered]@{
    script_version = $ScriptVersion; script_sha256 = (Get-FileHash $PSCommandPath -Algorithm SHA256).Hash.ToLowerInvariant()
    trade_date = $TradeDate; exported_at_ist = $now.ToString('yyyy-MM-dd HH:mm:ss')
    session = [ordered]@{ id = $session.Id; model_version = $session.ModelVersion; source_branch = $session.SourceBranch; source_commit = $session.SourceCommitSha; build_utc = $session.BuildUtc
        future_token = $session.FutureToken; future_symbol = $session.FutureSymbol; weekly_expiry = $session.WeeklyOptionExpiry; expiry_day = ($session.WeeklyOptionExpiry -eq $TradeDate); option_contracts = $contracts; bar_volume = $session.BaseBarVolume; atm_rule = $session.AtmRuleVersion }
    strategy_configs = @(Rows 'pev2_strategy_configs.csv' | ForEach-Object { [ordered]@{ strategy = $_.strategy_id; version = $_.version; config_hash = $_.config_hash } })
    bars = $n; last_bar_end_ist = $last; atm_unavailable_bars = $atmMissing; receive_gaps_over_5s = $gaps.Count; outages_over_60s = $outages.Count
    longest_gap_s = if ($gaps.Count) { ($gaps | ForEach-Object { [double]::Parse($_.gap_s, $inv) } | Measure-Object -Maximum).Maximum } else { 0 }
    session_grade = $grade; failed_checks = $failed; checks = $checks; files = @($list)
    not_included = 'raw option ticks; five-level raw books; application settings; credentials'
}
$manifest | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $work 'manifest.json') -Encoding UTF8
Move-Item $work $final
Write-Host "Export complete: $final  (grade: $grade$(if ($failed.Count) { '; failed: ' + ($failed -join ', ') }))"
