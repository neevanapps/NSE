# Unattended morning PAPER session start. Run elevated, from the protected deployment folder.
#   (no switch)    : checks, starts stopped services, waits for your FlatTrade login, waits for readiness, activates paper
#                    Execution from -ActivateFrom (09:25: the service starts then) and before -LatestActivation, confirms it and reports by Telegram.
#                    No entry can be placed before 09:30 IST: Execution:EntryNotBefore (checked here, enforced by the engine) holds them back.
#   -CheckOnly     : one read-only pass. Starts nothing, sends nothing, activates nothing.
#   -TestTelegram  : sends one test message and exits.
#   -CheckFlat     : read-only: shows whether the paper ledger holds an open position or pending entry, and exits.
# Temporary readiness failures are retried every 5 s. Configuration, build, static IP and ledger problems stop the run.
# It never restarts a running healthy service, never switches Execution off and never changes a strategy or risk setting.
# Database access uses the Dashboard's nse_dashboard connection settings, read-only. Secrets are never printed.
# Exit codes: 0 active (or nothing to do), 1 manual action needed, 2 abandoned at the deadline.
#Requires -RunAsAdministrator
param(
    [switch] $CheckOnly,
    [switch] $TestTelegram,
    [switch] $CheckFlat,
    [string] $LatestActivation = '14:30',
    [string] $ActivateFrom = '09:25',      # earliest service start; entries are held back to 09:30 by Execution:EntryNotBefore, which is verified before every activation
    # The approved release: a folder holding package.sha256.csv and release-manifest.json (made by New-ReleaseManifest.ps1).
    # The manifest's own SHA-256 is the ONE approval pin kept here. 'UNSET' refuses to start: the owner sets it at release approval.
    [string] $ReleaseDir = 'D:\NiftySignal\deployment\release',
    [string] $ReleaseManifestHash = 'UNSET',
    [int] $MinFreeMemoryGB = 4,
    [int] $MinFreeDiskGB = 20,
    [int] $RepeatWarningMinutes = 30
)
$ErrorActionPreference = 'Stop'
$app = 'D:\NiftySignal\app'
$strategyDir = "$app\Execution\paper-engine-v2-strategies\execution-service"
$activate = 'D:\NiftySignal\deployment\rehearsal\Set-PaperExecution.ps1'
$logDir = 'D:\NiftySignal\deployment\logs'
$psql = 'C:\Program Files\PostgreSQL\18\bin\psql.exe'
$mutexName = 'Global\NiftySignalPaperStart'
# everything release-specific comes from the pinned manifest (ManifestFailures fills these in); nothing about a release is hard-coded below
$expected = @()                # enabled strategy ids
$expectedVersions = @()        # 'ID@version' of the enabled strategies
$PlatformCommit = ''; $ExecutionCommit = ''
$manifest = $null
$summary = [ordered]@{}
$notified = @{}
$serviceStarts = @{}
$verifiedDashboard = @{}
# ---- basics ----------------------------------------------------------------------------------------------------------
function Now { Get-Date }
function Pause([int] $seconds) { Start-Sleep -Seconds $seconds }
function Today { (Now).ToString('yyyy-MM-dd') }
function At([string] $time) { [datetime]::ParseExact("$(Today) $time", 'yyyy-MM-dd HH:mm', $null) }
function Say([string] $text, [string] $colour = 'Gray') { Write-Host ('[{0:HH:mm:ss}] {1}' -f (Now), $text) -ForegroundColor $colour }
function StopManual([string] $reason) { throw "MANUAL: $reason" }
# the parser's own error message can quote the file, which holds passwords and tokens: it is never passed on
function LocalSettings([string] $service) {
    try { Get-Content -Raw "$app\$service\appsettings.Local.json" | ConvertFrom-Json }
    catch { StopManual "the $service appsettings.Local.json could not be read as JSON" }
}

# ---- Telegram (existing bot settings of an installed service) --------------------------------------------------------
function Send-Telegram([string] $text) {
    try {
        foreach ($s in 'Execution', 'Host', 'Observer', 'Dashboard') {
            $file = "$app\$s\appsettings.Local.json"
            if (-not (Test-Path -LiteralPath $file)) { continue }
            $t = (Get-Content -Raw $file | ConvertFrom-Json).Telegram
            if (-not ($t.BotToken -and $t.ChatId)) { continue }
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
            $null = Invoke-RestMethod -Method Post -TimeoutSec 15 -Uri "https://api.telegram.org/bot$($t.BotToken)/sendMessage" -Body @{ chat_id = [string]$t.ChatId; text = $text }
            return $true
        }
        Say 'Telegram: no BotToken/ChatId found in the installed settings' 'Yellow'
    }
    catch { Say 'Telegram send failed (details withheld because they can contain the bot token)' 'Yellow' }
    $false
}
# everyMinutes 0 = once per run; otherwise the same kind of message is repeated no more often than that
function Notify([string] $kind, [string] $text, [int] $everyMinutes = 0) {
    $last = $notified[$kind]
    if ($last -and ($everyMinutes -le 0 -or ((Now) - $last).TotalMinutes -lt $everyMinutes)) { return }
    Say "NOTIFY $kind - $text" 'Magenta'
    $notified[$kind] = Now
    if ($CheckOnly) { return }
    foreach ($try in 1..3) {
        if (Send-Telegram "NiftySignal PAPER $(Today): $text") { return }
        Pause 5
    }
}

# ---- database (read-only, application login) -------------------------------------------------------------------------
function Query([string] $connectionName, [string] $database, [string] $sql) {
    $settings = LocalSettings 'Dashboard'
    $b = New-Object System.Data.Common.DbConnectionStringBuilder
    $b.set_ConnectionString([string]$settings.ConnectionStrings.$connectionName)
    $get = { param($names) foreach ($n in $names) { if ($b.ContainsKey($n)) { return [string]$b[$n] } } }
    $user = & $get 'Username', 'User ID', 'User Name', 'UserId'
    if ($user -ne 'nse_dashboard') { StopManual "ConnectionStrings:$connectionName does not use the nse_dashboard login" }
    if (-not $database) { $database = & $get 'Database', 'DB' }
    $saved = $env:PGPASSWORD, $env:PGOPTIONS, $env:PGCONNECT_TIMEOUT
    try {
        $password = & $get 'Password', 'PSW', 'PWD'
        if ($password) { $env:PGPASSWORD = $password }
        $env:PGOPTIONS = '-c default_transaction_read_only=on -c statement_timeout=8000'
        $env:PGCONNECT_TIMEOUT = '5'
        $out = $sql | & $psql -X -w -q -t -A -v ON_ERROR_STOP=1 -h 127.0.0.1 -p 5433 -U $user -d $database
        if ($LASTEXITCODE -ne 0) { throw "read-only query on $database failed" }
        $out | Where-Object { $_ }
    }
    finally { $env:PGPASSWORD, $env:PGOPTIONS, $env:PGCONNECT_TIMEOUT = $saved }
}
function Ticks([string] $sql) { Query 'NiftySignalDb' '' $sql | Select-Object -First 1 }
function ObserverDb([string] $sql) { Query 'NiftySignalDb' 'niftysignal_adaptive_observer' $sql | Select-Object -First 1 }

# ---- services and logs: only lines written by the process that is running now -----------------------------------------
function ServiceStart([string] $short) {
    $s = Get-CimInstance Win32_Service -Filter "Name='NiftySignal$short'"
    if (-not $s -or $s.State -ne 'Running') { return $null }
    (Get-Process -Id $s.ProcessId).StartTime
}
function CurrentLines([string] $short, [string] $pattern, [datetime] $notBefore = [datetime]::MinValue) {
    $start = ServiceStart $short
    if (-not $start) { return }
    if ($notBefore -gt $start) { $start = $notBefore }
    $from = $start.ToString('yyyy-MM-dd HH:mm:ss')
    $files = @(Get-ChildItem "$app\$short\logs\*.log" -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -ge $start.AddSeconds(-5) })
    if (-not $files.Count) { return }
    Select-String -LiteralPath $files.FullName -Pattern $pattern | ForEach-Object { $_.Line } |
        Where-Object { $_ -match '^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d' -and $_.Substring(0, 19) -ge $from } | Sort-Object
}

# A running program keeps its files locked, so files that match the release are the build that is running.
function DashboardBuildFailures {
    $id = (Get-CimInstance Win32_Service -Filter "Name='NiftySignalDashboard'").ProcessId
    $process = Get-Process -Id $id
    if ($verifiedDashboard["$id $($process.StartTime.Ticks)"]) { return }
    if ($process.Path -notlike "$app\Dashboard\*") { return "the Dashboard process runs from '$($process.Path)'" }
    $list = "$ReleaseDir\package.sha256.csv"
    if ((Get-FileHash -LiteralPath $list).Hash -ne $manifest.packageListHash) { return 'the release hash list is not the one named by the approved manifest' }
    $files = @(Import-Csv $list | Where-Object { $_.File -match '^Dashboard\\NiftySignal\.[^\\]*\.(dll|exe)$' })
    if ($files.Count -lt 5) { return "only $($files.Count) Dashboard program files are listed in the release" }
    $bad = @($files | Where-Object { -not (Test-Path -LiteralPath "$app\$($_.File)") -or (Get-FileHash -LiteralPath "$app\$($_.File)").Hash -ne $_.Hash })
    if ($bad.Count) { return "$($bad.Count) Dashboard file(s) differ from $($PlatformCommit.Substring(0, 7)), first: $($bad[0].File)" }
    $verifiedDashboard["$id $($process.StartTime.Ticks)"] = $true
}

# Starts a stopped service (at most three times per run) and checks it, its build and, if asked, its static IP check.
# Returns temporary failures; stops the run on a wrong build or an unverified static IP.
function ServiceChecks([string] $short, [bool] $egress) {
    $name = "NiftySignal$short"
    $status = [string](Get-Service $name).Status
    if ($status -eq 'Stopped' -and -not $CheckOnly) {
        $serviceStarts[$short] = 1 + [int]$serviceStarts[$short]
        if ($serviceStarts[$short] -gt 3) { StopManual "$name keeps stopping (3 starts tried)" }
        Say "starting $name"
        try { Start-Service $name } catch { Say "start of $name failed: $($_.Exception.Message)" 'Yellow' }
        Pause 3
        $status = [string](Get-Service $name).Status
    }
    $summary["Service $short"] = $status
    if ($status -ne 'Running') { return "$name is $status" }
    $age = ((Now) - (ServiceStart $short)).TotalSeconds

    if ($short -eq 'Dashboard') {
        # the Dashboard writes no build line to its log: its running program files are compared with the approved release
        $problem = DashboardBuildFailures
        $summary["Build $short"] = $(if ($problem) { 'NOT CONFIRMED' } else { "$($PlatformCommit.Substring(0, 7)) (files match)" })
        if ($problem) { StopManual $problem }
    }
    else {
        $build = CurrentLines $short 'Build identity' | Select-Object -Last 1
        if ($build -match $PlatformCommit) { $summary["Build $short"] = $PlatformCommit.Substring(0, 7) }
        else {
            $summary["Build $short"] = 'NOT CONFIRMED'
            if ($build -or $age -gt 120) { StopManual "$short build identity is not $($PlatformCommit.Substring(0, 7))" }
            return "$short build line not written yet"
        }
    }
    if (-not $egress) { return }
    $line = CurrentLines $short 'egress check:' | Select-Object -Last 1
    if ($line -match 'egress check: "?Verified') { $summary["TrueIP $short"] = 'Verified'; return }
    $summary["TrueIP $short"] = 'NOT VERIFIED'
    $since = $age
    if ($line) { $since = ((Now) - [datetime]::ParseExact($line.Substring(0, 19), 'yyyy-MM-dd HH:mm:ss', $null)).TotalSeconds }
    if ($since -gt 120) { StopManual "$short static IP (TrueIP) is not verified" }
    "$short static IP check pending"
}
function DashboardChecks {
    $f = @(ServiceChecks 'Dashboard' $true)
    $code = $null
    try { $code = (Invoke-WebRequest -UseBasicParsing -TimeoutSec 5 'http://localhost:5210/login').StatusCode } catch { }
    if ($code -ne 200) { $f += 'Dashboard page not responding' }
    $f
}
function PlatformChecks { ServiceChecks 'Host' $true; ServiceChecks 'Observer' $false }
function TokenSaved {
    [int](Ticks "SELECT count(*) FROM flattrade_session WHERE ""Id"" = 1 AND ""Token"" IS NOT NULL AND ""IssuedAt"" >= '$(Today) 06:00:00+05:30';") -eq 1
}

# ---- configuration (fatal when wrong) --------------------------------------------------------------------------------
function ExecutionEnabled { [bool](LocalSettings 'Execution').Execution.Enabled }
function ExecutionRunning { (Get-Service NiftySignalExecution).Status -eq 'Running' }
function LedgerState {
    $row = Query 'TradingPaperLive' '' 'SELECT row_to_json(t) FROM (SELECT epoch, owner, heartbeat_utc_ticks, trade_date, status, snapshot_json FROM pev2.pev2_execution_state) t;' | Select-Object -First 1
    if (-not $row) { return $null }
    $state = $row | ConvertFrom-Json
    $snapshot = $null; $open = @(); $pending = @()
    if ($state.snapshot_json) {
        $snapshot = $state.snapshot_json | ConvertFrom-Json
        $open = @($snapshot.Positions | Where-Object { $_ -and $_.State -ne 'Closed' })
        $pending = @($snapshot.Strategies | Where-Object { $_ -and $null -ne $_.Pending })
    }
    [pscustomobject]@{
        Row = $state; Snapshot = $snapshot; Open = $open; Pending = $pending
        HeartbeatAge = ([datetime]::UtcNow - (New-Object datetime -ArgumentList ([long]$state.heartbeat_utc_ticks), 'Utc')).TotalSeconds
    }
}
# The pinned release manifest: the only source of what this release must be. Every problem is returned as text; nothing is changed.
function ManifestFailures {
    if ($script:manifest) { return }
    if ($ReleaseManifestHash -notmatch '^[0-9A-Fa-f]{64}$') { return 'the release manifest hash is not pinned (ReleaseManifestHash is UNSET): the release has not been approved' }
    $file = "$ReleaseDir\release-manifest.json"
    if (-not (Test-Path -LiteralPath $file)) { return "release manifest not found: $file" }
    if ((Get-FileHash -LiteralPath $file).Hash -ne $ReleaseManifestHash) { return 'the release manifest is not the approved one (hash differs)' }
    try { $m = Get-Content -Raw -LiteralPath $file | ConvertFrom-Json } catch { return 'the release manifest is not valid JSON' }
    $problems = @()
    if ($m.schemaVersion -ne 1) { $problems += 'manifest schemaVersion is not 1' }
    foreach ($c in 'platformCommit', 'executionCommit') { if ([string]$m.$c -notmatch '^[0-9a-f]{40}$') { $problems += "manifest $c is not a 40-character commit" } }
    if ([string]$m.packageListHash -notmatch '^[0-9A-Fa-f]{64}$') { $problems += 'manifest packageListHash is missing' }
    if ($m.paperOnly -ne $true) { $problems += 'manifest does not declare a paper-only release' }
    $list = @($m.strategies)
    if (-not $list.Count) { $problems += 'manifest lists no strategies' }
    $required = 'id', 'file', 'version', 'sha256', 'enabled', 'capital', 'lots', 'maxDailyTrades', 'maxDailyLoss'
    foreach ($s in $list) {
        foreach ($p in $required) { if ($null -eq $s.$p -or "$($s.$p)" -eq '') { $problems += "manifest strategy '$($s.id)' has no $p" } }
    }
    if (@($list | Group-Object id | Where-Object Count -gt 1).Count) { $problems += 'manifest lists a strategy id twice' }
    $enabledIds = @($list | Where-Object { $_.enabled -eq $true } | ForEach-Object { $_.id })
    if (-not $enabledIds.Count) { $problems += 'manifest enables no strategy' }
    foreach ($s in $list) { if ($s.avg5Parent -and $enabledIds -cnotcontains $s.avg5Parent) { $problems += "$($s.id): avg5Parent '$($s.avg5Parent)' is not an enabled strategy of the release" } }
    if ($problems.Count) { return $problems }
    $script:manifest = $m
    $script:PlatformCommit = $m.platformCommit; $script:ExecutionCommit = $m.executionCommit
    $script:expected = @($enabledIds | Sort-Object)
    $script:expectedVersions = @($list | Where-Object { $_.enabled -eq $true } | ForEach-Object { "$($_.id)@$($_.version)" } | Sort-Object)
}
function StrategyFailures {
    $dir = Get-Item -LiteralPath $strategyDir -ErrorAction SilentlyContinue
    if (-not $dir) { return "strategy folder not found: $strategyDir" }
    $files = @(Get-ChildItem -LiteralPath $strategyDir -Filter '*.json' -File)
    $known = @($manifest.strategies | ForEach-Object { $_.file })
    foreach ($f in $files) { if ($known -cnotcontains $f.Name) { "strategy file not in the approved release: $($f.Name)" } }
    foreach ($m in $manifest.strategies) {
        $path = Join-Path $strategyDir $m.file
        if (-not (Test-Path -LiteralPath $path)) { "$($m.id): strategy file $($m.file) is missing"; continue }
        if ((Get-FileHash -LiteralPath $path).Hash -ne $m.sha256) { "$($m.id): strategy file differs from the approved release (hash)"; continue }
        try { $s = Get-Content -Raw -LiteralPath $path | ConvertFrom-Json } catch { "$($m.id): strategy file is not valid JSON"; continue }
        # the file's own values must also equal the manifest (a manifest built from other files would be caught here)
        if ($s.strategyId -cne $m.id) { "$($m.id): file declares strategy $($s.strategyId)" }
        if ("$($s.version)" -ne "$($m.version)") { "$($m.id): version $($s.version), approved $($m.version)" }
        if ([bool]$s.enabled -ne [bool]$m.enabled) { "$($m.id): enabled $($s.enabled), approved $($m.enabled)" }
        if ($s.capital.virtualCapital -ne $m.capital) { "$($m.id): capital $($s.capital.virtualCapital), approved $($m.capital)" }
        if ($s.quantity.lots -ne $m.lots) { "$($m.id): lots $($s.quantity.lots), approved $($m.lots)" }
        if ($s.risk.maxDailyTrades -ne $m.maxDailyTrades) { "$($m.id): max daily trades $($s.risk.maxDailyTrades), approved $($m.maxDailyTrades)" }
        if ($s.risk.maxDailyLoss -ne $m.maxDailyLoss) { "$($m.id): daily loss limit $($s.risk.maxDailyLoss), approved $($m.maxDailyLoss)" }
        if ([string]$s.avg5Parent -cne [string]$m.avg5Parent) { "$($m.id): avg5Parent '$($s.avg5Parent)', approved '$($m.avg5Parent)'" }
    }
}
# Shadow/Paper only: the Execution program has no broker/order-routing assembly, and its local settings carry no live-routing switch.
function PaperOnlyFailures {
    $broker = @(Get-ChildItem -LiteralPath "$app\Execution" -Filter '*.dll' -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -match 'FlatTrade|Broker|OrderRouting' })
    if ($broker.Count) { "Execution folder holds order-routing assembly: $($broker[0].Name)" }
    $json = (Get-Content -Raw -LiteralPath "$app\Execution\appsettings.Local.json" -ErrorAction SilentlyContinue)
    foreach ($key in @($manifest.forbiddenSettingKeys)) { if ($json -match ('"' + [regex]::Escape($key) + '"')) { "Execution appsettings.Local.json contains the forbidden live-routing setting '$key'" } }
}
function DeployedBuildFailures {
    $list = "$ReleaseDir\package.sha256.csv"
    if (-not (Test-Path -LiteralPath $list)) { return "release package list not found: $list" }
    if ((Get-FileHash -LiteralPath $list).Hash -ne $manifest.packageListHash) { return 'the release hash list is not the one named by the approved manifest' }
    $entries = @(Import-Csv $list)
    $execution = @($entries | Where-Object { $_.File -like 'Execution\*' })
    if ($execution.Count -lt 70) { return "only $($execution.Count) Execution release files are listed" }
    $checked = 0; $bad = @()
    foreach ($entry in $entries) {
        if ($entry.File -match 'appsettings[^\\]*\.json$|paper-engine-v2-strategies') { continue }       # settings are deployment-specific; strategy files are checked against the manifest
        $target = Join-Path $app $entry.File
        $checked++
        if (-not (Test-Path -LiteralPath $target) -or (Get-FileHash -LiteralPath $target).Hash -ne $entry.Hash) { $bad += $target }
    }
    if ($checked -lt 600) { return "only $checked release files were compared" }
    if ($bad.Count) { "$($bad.Count) deployed file(s) differ from the approved release $($ExecutionCommit.Substring(0, 7)), first: $($bad[0])" }
}
# No entry before 09:30 IST whatever the strategy files allow (they open at 09:20): the engine setting must be present and not earlier than 09:30. Local settings override the shipped file.
function EntryGateFailures {
    $value = $null
    foreach ($name in 'appsettings.json', 'appsettings.Local.json') {
        $file = "$app\Execution\$name"
        if (-not (Test-Path -LiteralPath $file)) { continue }
        try { $j = Get-Content -Raw -LiteralPath $file | ConvertFrom-Json } catch { return "Execution $name could not be read as JSON" }
        if ($j.Execution -and $j.Execution.PSObject.Properties.Name -contains 'EntryNotBefore') { $value = [string]$j.Execution.EntryNotBefore }
    }
    if ($value -notmatch '^\d\d:\d\d(:\d\d)?$') { return "Execution:EntryNotBefore is not set ('$value'): entries would not be held back to 09:30" }
    if ([timespan]$value -lt [timespan]'09:30') { return "Execution:EntryNotBefore is $value, earlier than 09:30" }
}
function ConfigurationFailures {
    $zone = (Get-TimeZone).Id
    if ($zone -ne 'India Standard Time') { "timezone is $zone" }
    $m = @(ManifestFailures)
    if ($m.Count) { return $m }
    StrategyFailures
    PaperOnlyFailures
    EntryGateFailures
    DeployedBuildFailures
}
function EnsureDatabase {
    if ((Get-Service 'postgresql-nse-prod').Status -eq 'Stopped' -and -not $CheckOnly) { Start-Service 'postgresql-nse-prod' }
    foreach ($try in 1..12) {
        try {
            $null = Ticks 'SELECT 1;'; $null = ObserverDb 'SELECT 1;'; $null = LedgerState
            $summary['Service PostgreSQL'] = [string](Get-Service 'postgresql-nse-prod').Status
            return
        }
        catch { if ($_.Exception.Message -like 'MANUAL:*' -or $try -eq 12 -or $CheckOnly) { StopManual "database not readable with the application login: $($_.Exception.Message)" } }
        Pause 5
    }
}

# ---- readiness (temporary failures) ----------------------------------------------------------------------------------
function MachineFailures {
    $offset = w32tm /stripchart /computer:time.windows.com /samples:1 /dataonly | Select-String ',\s*([+-]\d+\.\d+)s' | Select-Object -Last 1
    if (-not $offset) { 'clock offset could not be measured' }
    elseif ([math]::Abs([double]::Parse($offset.Matches[0].Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture)) -gt 1) { "clock offset $($offset.Matches[0].Groups[1].Value) s" }
    $free = (Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory / 1MB
    if ($free -lt $MinFreeMemoryGB) { 'free memory {0:0.0} GB' -f $free }
    foreach ($d in 'C', 'D') { $gb = (Get-PSDrive $d).Free / 1GB; if ($gb -lt $MinFreeDiskGB) { '{0}: free disk {1:0} GB' -f $d, $gb } }
}
# Uses what the Observer itself publishes (runtime state, publications, anchor, processed position) plus arrival of raw ticks.
# No market metric is calculated here; the engine keeps its own per-trade coverage and quote gates.
function Readiness {
    $owner = CurrentLines 'Observer' 'Adaptive observer ownership acquired|Adaptive observer ownership was lost' | Select-Object -Last 1
    if ($owner -notmatch 'acquired') { 'Observer ownership is not held' }
    $row = ObserverDb @"
SELECT row_to_json(t) FROM (SELECT s."Id" AS id, s."FutureToken" AS future, s."WeeklyOptionExpiry" AS expiry, s."OptionUniverseJson" AS universe,
 s."ResidualAnchorCompletedAtUtc" IS NOT NULL AS anchor, r."RuntimeStatus" AS status, extract(epoch FROM now() - r."LastHeartbeatUtc") AS beat,
 r."LastProcessedSourceAvailableAtUtc" AS processed, extract(epoch FROM now() - r."LastProcessedSourceAvailableAtUtc") AS behind
 FROM adaptive_sessions s LEFT JOIN adaptive_observer_runtime r ON r."SessionId" = s."Id"
 WHERE s."TradeDate" = '$(Today)' AND s."ModelVersion" = 'adaptive-fixed13650-v1' ORDER BY s."Id" DESC LIMIT 1) t;
"@
    if (-not $row) { return 'no Observer session for today yet' }
    $o = $row | ConvertFrom-Json
    $id = [long]$o.id
    if ($o.status -ne 2) { "Observer is not Live (state $($o.status))" }
    if ($null -eq $o.beat -or $o.beat -gt 10) { "Observer heartbeat age $($o.beat) s" }
    $summary['Observer heartbeat age'] = '{0:0.0} s' -f [double]$o.beat
    if (-not $o.anchor) { '09:30 residual anchor not present' }
    $bars = [string](ObserverDb "SELECT count(*) FILTER (WHERE ""Verified"") || ' ' || coalesce(max(""BarSeq""), 0) FROM adaptive_bar_publications WHERE ""SessionId"" = $id;")
    $verified = [int]$bars.Split(' ')[0]; $last = [int]$bars.Split(' ')[1]
    $summary['Verified bars'] = $verified
    if ($verified -lt 20) { "only $verified of 20 verified bars" }

    $universe = $o.universe | ConvertFrom-Json
    $options = @($universe | ForEach-Object { $_ } | Where-Object { ([string]$_.ExpiryDate).StartsWith([string]$o.expiry) })
    $all = @($options | ForEach-Object { [string]$_.Token }) + [string]$o.future
    if (-not $o.future -or -not $options.Count -or @($all | Where-Object { $_ -notmatch '^\w+$' }).Count) { return 'session instruments are incomplete' }
    $allList = "'" + ($all -join "','") + "'"
    $recent = '"Id" > (SELECT coalesce(max("Id"), 0) - 200000 FROM ticks)'

    if ($null -eq $o.processed) { 'Observer processed position unknown' }
    else {
        $waiting = 0
        if ($o.behind -gt 5) { $waiting = [long](Ticks "SELECT count(*) FROM ticks WHERE $recent AND ""Token"" IN ($allList) AND ""ReceivedAt"" > '$($o.processed)' AND ""ReceivedAt"" < now() - interval '5 seconds';") }
        if ($waiting -gt 0) { "processing lag above 5 s ($waiting ticks waiting)"; $summary['Processing lag'] = 'ABOVE 5 s' }
        else { $summary['Processing lag'] = 'within the 5 s gate' }
    }

    # the ten contracts of the Dashboard's TOTAL grid: the latest bar's centre strike and two listed strikes each side
    $centre = ObserverDb "SELECT ""CenterStrike"" FROM adaptive_option_band_bars WHERE ""SessionId"" = $id AND ""BarSeq"" = $last AND ""CenterStrike"" > 0 LIMIT 1;"
    $strikes = @($options | ForEach-Object { [double]$_.Strike } | Sort-Object -Unique)
    $at = -1
    if ($centre) { $at = [array]::IndexOf([double[]]$strikes, [double]$centre) }
    if ($at -lt 2 -or $at -gt $strikes.Count - 3) { return 'centre strike of the latest bar is not available' }
    $wanted = $strikes[($at - 2)..($at + 2)]
    $near = @($options | Where-Object { $wanted -contains [double]$_.Strike } | ForEach-Object { [string]$_.Token })
    if ($near.Count -ne 10) { "expected 10 option contracts around the centre, found $($near.Count)" }
    $nearList = "'" + ($near -join "','") + "'"

    # coverage as published by the Observer: latest 10 bars verified, with its futures bar and its row for each contract
    $cover = [string](ObserverDb @"
SELECT (SELECT count(*) FROM adaptive_bar_publications WHERE "SessionId" = $id AND "Verified" AND "BarSeq" > $($last - 10) AND "BarSeq" <= $last) || ' ' ||
 (SELECT count(*) FROM adaptive_future_bars WHERE "SessionId" = $id AND "BarSeq" > $($last - 10) AND "BarSeq" <= $last) || ' ' ||
 (SELECT count(*) FROM (SELECT DISTINCT "BarSeq", "Token" FROM adaptive_option_strike_bars WHERE "SessionId" = $id AND "BarSeq" > $($last - 10) AND "BarSeq" <= $last AND "Token" IN ($nearList)) x);
"@)
    if ($cover -ne '10 10 100') { "metric coverage of the latest 10 bars is '$cover', needs '10 10 100'" }

    $tokens = @([string]$o.future) + $near
    $tokenList = "'" + ($tokens -join "','") + "'"
    $age = @{}
    Query 'NiftySignalDb' '' "SELECT ""Token"" || ' ' || round(extract(epoch FROM now() - max(""ReceivedAt""))::numeric, 1) FROM ticks WHERE $recent AND ""Token"" IN ($tokenList) AND ""ReceivedAt"" > now() - interval '60 seconds' GROUP BY ""Token"";" |
        ForEach-Object { $p = ([string]$_).Split(' '); $age[$p[0]] = [double]::Parse($p[1], [Globalization.CultureInfo]::InvariantCulture) }
    if (-not $age.ContainsKey([string]$o.future) -or $age[[string]$o.future] -gt 5) { 'current future has no tick in the last 5 s' }
    $stale = @($near | Where-Object { -not $age.ContainsKey($_) -or $age[$_] -gt 15 })
    if ($stale.Count) { "$($stale.Count) of 10 near-ATM options have no tick in the last 15 s" }
    $summary['Market data'] = "future + $(10 - $stale.Count)/10 near-ATM options current"

    $lots = [string](Ticks "SELECT count(DISTINCT ""Token"") || ' ' || count(*) FILTER (WHERE ""LotSize"" <> 65) FROM instruments WHERE ""AsOfDate"" = '$(Today)' AND ""Token"" IN ($tokenList);")
    if ($lots -ne "$($tokens.Count) 0") { "instrument master check '$lots', needs '$($tokens.Count) 0' (found, lot size not 65)" }

    foreach ($s in 'Host', 'Observer') {
        $bad = @(CurrentLines $s '\[(ERR|FTL)\]|Reconnecting|RecoveryFailed|live processing failed|discovery sessions missing' (Now).AddMinutes(-2))
        if ($bad.Count) { "$s logged $($bad.Count) error/reconnect line(s) in the last 2 minutes" }
    }
}

# ---- activation and confirmation -------------------------------------------------------------------------------------
function Invoke-Activation {
    powershell -NoProfile -File $activate -State On -NonInteractivePaper | Out-Host
    $LASTEXITCODE -eq 0
}
function ExecutionFailures {
    $build = CurrentLines 'Execution' "Build identity.*$ExecutionCommit" | Select-Object -Last 1
    $summary['Build Execution'] = $(if ($build) { $ExecutionCommit.Substring(0, 7) } else { 'NOT CONFIRMED' })
    if (-not $build) { 'Execution build identity not confirmed' }
    if (-not (CurrentLines 'Execution' 'Execution ownership taken')) { 'ledger ownership not taken by the running process' }
    $loaded = @(CurrentLines 'Execution' 'Strategy ' | ForEach-Object { if ($_ -cmatch 'Strategy "?([A-Z0-9_]+)"? v(\S+?)"? "?ENABLED') { "$($Matches[1])@$($Matches[2])" } } | Sort-Object -Unique)
    if (($loaded -join ',') -cne ($expectedVersions -join ',')) { "loaded ENABLED strategies (id@version): $($loaded -join ', ')" }
    $s = LedgerState
    if (-not $s -or -not $s.Snapshot) { return 'no execution state in the ledger' }
    if ($s.Row.trade_date -ne (Today)) { "ledger state is for '$($s.Row.trade_date)'" }
    if ($s.HeartbeatAge -gt 10) { 'execution heartbeat is {0:0} s old' -f $s.HeartbeatAge }
    if ($s.Snapshot.Reconciled -ne $true) { 'ledger is not reconciled' }
    $inState = @($s.Snapshot.Strategies | ForEach-Object { $_.StrategyId } | Sort-Object)
    if (($inState -join ',') -cne ($expected -join ',')) { "strategies in the ledger state: $($inState -join ', ')" }
    $summary['Execution'] = "status $($s.Row.status), reconciled $($s.Snapshot.Reconciled)"
    $summary['Entry block'] = $(if ($s.Snapshot.EntryBlock) { $s.Snapshot.EntryBlock } else { 'none' })
    $summary['Open positions'] = $s.Open.Count
}
function ReportActive([string] $how) {
    $summary['Service Execution'] = 'Running'
    Notify 'active' ("$how at $((Now).ToString('HH:mm:ss')) IST. Execution build $($ExecutionCommit.Substring(0, 7)). $($expected.Count) strategies: $($expected -join ', '). " +
        "Verified bars $($summary['Verified bars']). Processing lag $($summary['Processing lag']). TrueIP Host $($summary['TrueIP Host']), Dashboard $($summary['TrueIP Dashboard']). " +
        "Ledger reconciled. Entry block: $($summary['Entry block']).")
}

function ConfirmLedgerClean {
    $s = LedgerState
    if ($s -and ($s.Open.Count -or $s.Pending.Count)) {
        StopManual "ledger shows $($s.Open.Count) open/unresolved position(s) and $($s.Pending.Count) pending entry(ies) (state of $($s.Row.trade_date)). Execution was not started, restarted or changed"
    }
}

# ---- the workflow ----------------------------------------------------------------------------------------------------
function Invoke-PaperStart {
    try {
        if ((Now).DayOfWeek -in 'Saturday', 'Sunday') { Say 'weekend: nothing to do'; return 0 }
        $deadline = At $LatestActivation
        if ($ActivateFrom -notmatch '^\d\d:\d\d$' -or (At $ActivateFrom) -lt (At '09:25') -or (At $ActivateFrom) -ge (At '09:30')) { StopManual 'ActivateFrom must be between 09:25 and 09:30' }
        if ($deadline -le (At '09:30') -or $deadline -gt (At '15:00')) { StopManual 'LatestActivation must be after 09:30 and not after the 15:00 entry cutoff' }
        $bad = @(ConfigurationFailures)
        if ($bad.Count) { StopManual ($bad -join '; ') }
        EnsureDatabase
        # Execution already on and healthy today: report it, touch nothing
        # -CheckOnly carries on, so that the Observer and market data checks are also exercised during a live session
        if (-not $CheckOnly -and (ExecutionEnabled) -and (ExecutionRunning) -and (Now) -ge (At $ActivateFrom) -and -not @(ExecutionFailures).Count) {
            Say 'Execution is already running and healthy with the expected configuration: session is active. Nothing changed.' 'Green'
            return 0
        }
        if (-not ((ExecutionEnabled) -and (ExecutionRunning))) { ConfirmLedgerClean }

        $passes = 0; $waitingFor = @(); $printed = [datetime]::MinValue
        while ($true) {
            $live = (ExecutionEnabled) -and (ExecutionRunning)
            if ((Now) -ge $deadline -and -not $CheckOnly) {
                if ($live) { StopManual "Execution is on but could not be confirmed healthy by $LatestActivation : $($waitingFor -join '; ')" }
                Notify 'abandoned' "automatic activation ABANDONED at $LatestActivation IST. Execution was not activated. Last waiting on: $($waitingFor -join '; ')"
                return 2
            }
            try {
                $waitingFor = @(DashboardChecks)
                if (-not $waitingFor.Count -or $CheckOnly) {
                    if (-not (TokenSaved)) {
                        $waitingFor += "today's FlatTrade login"
                        if ((Now) -ge (At '08:45')) { Notify 'login' 'waiting for your FlatTrade login on the Dashboard (no other FlatTrade login on any device).' $RepeatWarningMinutes }
                    }
                    if ($waitingFor.Count -eq 0 -or $CheckOnly) {
                        $waitingFor += @(PlatformChecks)
                        $waitingFor += @(Readiness)
                        $waitingFor += @(MachineFailures)
                        if ((Now) -ge (At '08:50') -and (CurrentLines 'Host' 'No valid FlatTrade session token' (Now).AddMinutes(-5))) {
                            Notify 'credentials' 'Host reports no valid FlatTrade session token: log in again on the Dashboard; if it stays, check the Host.' $RepeatWarningMinutes
                        }
                    }
                }
            }
            catch {
                if ($_.Exception.Message -like 'MANUAL:*') { throw }
                $waitingFor = @("a check could not run (line $($_.InvocationInfo.ScriptLineNumber)): $($_.Exception.Message)")
            }
            $waitingFor = @($waitingFor | Where-Object { $_ })

            if ($CheckOnly) {
                if ($live) { $waitingFor += @(ExecutionFailures) }
                if ($waitingFor.Count) { $waitingFor | ForEach-Object { Say "NOT READY: $_" 'Yellow' }; return 1 }
                Say 'all read-only checks passed; nothing was changed' 'Green'; return 0
            }

            if (-not $waitingFor.Count) { $passes++ } else { $passes = 0 }
            if ($passes -ge 3 -and (Now) -ge (At $ActivateFrom)) {
                if ($live) {
                    $f = @(ExecutionFailures)
                    if (-not $f.Count) { ReportActive 'Session already ACTIVE, confirmed'; return 0 }
                    if ($f -contains 'ledger is not reconciled') { StopManual 'running Execution reports the ledger is not reconciled' }
                    $waitingFor = $f; $passes = 0
                }
                else {
                    # last checks immediately before activating
                    $bad = @(ConfigurationFailures)
                    if ($bad.Count) { StopManual ($bad -join '; ') }
                    ConfirmLedgerClean
                    $final = @(@(DashboardChecks) + @(PlatformChecks) | Where-Object { $_ })
                    if (-not (TokenSaved)) { $final = @($final) + "today's FlatTrade login" }
                    if (-not @($final).Count -and (Now) -lt $deadline) {
                        Say 'activating PAPER Execution' 'Cyan'
                        if (-not (Invoke-Activation)) { StopManual 'the activation script failed. Check Execution.Enabled and the service before doing anything' }
                        $by = (Now).AddSeconds(180)
                        do { Pause 5; $f = @(ExecutionFailures) } while ($f.Count -and (Now) -lt $by)
                        if ($f.Count) { StopManual "Execution was switched ON but is not confirmed: $($f -join '; '). It was NOT switched off; check the Dashboard for positions" }
                        ReportActive 'Paper trading ACTIVATED'
                        return 0
                    }
                    $waitingFor = @($final); $passes = 0
                }
            }

            if ($waitingFor.Count) {
                if (((Now) - $printed).TotalSeconds -ge 60) { $printed = Now; Say "waiting: $($waitingFor -join '; ')" 'Yellow' }
                if ((Now) -ge (At '09:35')) { Notify 'delayed' "activation DELAYED, retrying until $LatestActivation. Waiting on: $($waitingFor -join '; ')" $RepeatWarningMinutes }
            }
            Pause 5
        }
    }
    catch {
        $reason = $_.Exception.Message -replace '^MANUAL: ', ''
        if ($_.Exception.Message -notlike 'MANUAL:*') { $reason = "unexpected error at line $($_.InvocationInfo.ScriptLineNumber): $reason" }
        Say "stopped: $reason`n$($_.ScriptStackTrace)" 'Red'
        Notify 'manual' "MANUAL ACTION needed, automatic start stopped: $reason"
        return 1
    }
}

function Start-Single {
    $mutex = New-Object System.Threading.Mutex($false, $mutexName)
    $owned = $false
    try {
        try { $owned = $mutex.WaitOne(0) } catch [System.Threading.AbandonedMutexException] { $owned = $true }
        if (-not $owned) { Say 'another startup run is already in progress: nothing to do'; return 0 }
        Invoke-PaperStart
    }
    finally { if ($owned) { $mutex.ReleaseMutex() }; $mutex.Dispose() }
}

# read-only: the last state the paper engine stored; used before deploying, or while Execution is stopped
function Show-LedgerFlat {
    $s = LedgerState
    if (-not $s -or -not $s.Snapshot) { Write-Host 'NOT CONFIRMED: the ledger holds no execution state'; return 1 }
    Write-Host "ledger state of $($s.Row.trade_date): status $($s.Row.status), reconciled $($s.Snapshot.Reconciled), last report $([int]$s.HeartbeatAge) s ago"
    Write-Host "open or unresolved positions: $($s.Open.Count); pending entries: $($s.Pending.Count)"
    Write-Host "Execution:Enabled $(ExecutionEnabled); service $((Get-Service NiftySignalExecution).Status)"
    if ($s.Open.Count -or $s.Pending.Count) { Write-Host 'NOT FLAT' -ForegroundColor Red; return 1 }
    Write-Host 'FLAT' -ForegroundColor Green
    0
}

if ($CheckFlat) {
    try { exit (Show-LedgerFlat | Select-Object -Last 1) }
    catch { Write-Host "NOT CONFIRMED: $($_.Exception.Message -replace '^MANUAL: ', '')"; exit 1 }
}
if ($TestTelegram) {
    if (Send-Telegram 'NiftySignal PAPER: startup notification test') { Write-Host 'Telegram accepted the test message'; exit 0 }
    Write-Host 'Telegram test FAILED'; exit 1
}
$transcript = $false
if (-not $CheckOnly) {
    try { $null = New-Item -ItemType Directory -Force $logDir; $null = Start-Transcript -Path ("$logDir\paper-start-{0:yyyyMMdd-HHmmss}.log" -f (Get-Date)); $transcript = $true } catch { Write-Host 'transcript could not be started' }
}
$code = Start-Single | Select-Object -Last 1
Write-Host "`nSummary"
$summary.GetEnumerator() | ForEach-Object { Write-Host ('  {0,-24} {1}' -f $_.Key, $_.Value) }
Write-Host "  Exit code $code"
if ($transcript) { $null = Stop-Transcript }
exit $code
