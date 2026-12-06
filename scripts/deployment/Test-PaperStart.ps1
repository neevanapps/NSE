# Syntax check and simulated scenarios for Start-PaperSession.ps1. Not elevated. Nothing real is touched: only the
# function definitions are loaded, and every function that reads or changes the machine is replaced by a fake.
$ErrorActionPreference = 'Stop'
$syntaxErrors = 0
foreach ($name in 'Start-PaperSession.ps1', 'Set-PaperExecution.ps1') {
    $tokens = $null; $errors = $null
    $tree = [System.Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot $name), [ref]$tokens, [ref]$errors)
    Write-Host "syntax $name : $($errors.Count) error(s)"
    $errors | ForEach-Object { Write-Host "  line $($_.Extent.StartLineNumber): $($_.Message)" }
    $syntaxErrors += $errors.Count
    if ($name -eq 'Start-PaperSession.ps1') { $startTree = $tree }
}
if ($syntaxErrors) { exit 1 }
# blank lines in front keep the line numbers in error messages equal to those of Start-PaperSession.ps1
$startTree.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $false) |
    ForEach-Object { . ([scriptblock]::Create(("`n" * ($_.Extent.StartLineNumber - 1)) + $_.Extent.Text)) }

$app = 'Z:\does-not-exist'; $mutexName = 'Local\NiftySignalPaperStartTest'
$ExecutionCommit = 'f7a6956f7c67e3cb4e13c3f592a41c06cfc1c37c'; $RepeatWarningMinutes = 30; $CheckOnly = $false; $ActivateFrom = '09:25'
$expected = @('A', 'B', 'C', 'D', 'E', 'F')

# fakes
function Now { $script:clock }
function Pause([int] $seconds) { $script:clock = $script:clock.AddSeconds($seconds) }
function Say([string] $text) { $script:said.Add(('{0:HH:mm:ss} {1}' -f $script:clock, $text)) }
function Send-Telegram([string] $text) { $script:sent.Add($text); $true }
# a check with nothing to report must output nothing at all: returning $null would count as one (empty) failure
function ConfigurationFailures { if ($script:configProblem) { $script:configProblem } }
function EnsureDatabase { }
function DashboardChecks { }
function PlatformChecks { if ($script:egressBad) { StopManual 'Host static IP (TrueIP) is not verified' } }
function TokenSaved { $script:clock -ge $script:tokenAt }
function Readiness { if ($script:clock -lt $script:readyAt) { 'only 12 of 20 verified bars' } else { $summary['Verified bars'] = 25; $summary['Processing lag'] = 'within the 5 s gate' } }
function MachineFailures { }
function CurrentLines { }
function ExecutionEnabled { $script:enabled }
function ExecutionRunning { $script:running }
function ExecutionFailures { if (-not ($script:enabled -and $script:running)) { 'not running' } else { $summary['Entry block'] = 'none' } }
function LedgerState { [pscustomobject]@{ Open = @($script:open); Pending = @(); Row = [pscustomobject]@{ trade_date = '2026-11-30' } } }
function Invoke-Activation { $script:activations++; $script:activatedAt = $script:clock; $script:enabled = $true; $script:running = $true; $true }

$failed = 0; $total = 0
# exactly one sent message matches the pattern
function SentOnce([string] $pattern) { @($script:sent | Where-Object { $_ -match $pattern }).Count -eq 1 }
function Scenario([string] $title, [hashtable] $set, [scriptblock] $verify) {
    $script:total++; $script:said = New-Object System.Collections.Generic.List[string]
    $script:clock = [datetime]'2026-12-02 08:00'; $script:tokenAt = [datetime]'2026-12-02 08:20'; $script:readyAt = [datetime]'2026-12-02 08:30'
    $script:enabled = $false; $script:running = $false; $script:egressBad = $false; $script:configProblem = $null; $script:open = @()
    $script:activations = 0; $script:activatedAt = $null; $script:sent = New-Object System.Collections.Generic.List[string]
    $script:LatestActivation = '14:30'; $script:ActivateFrom = '09:25'
    $summary.Clear(); $notified.Clear(); $serviceStarts.Clear()
    foreach ($k in $set.Keys) { Set-Variable -Scope Script -Name $k -Value $set[$k] }
    $code = $null; $ok = $false; $crash = $null
    try { $code = Start-Single | Select-Object -Last 1; $ok = [bool](& $verify $code) }
    catch { $crash = "$($_.Exception.Message)`n$($_.ScriptStackTrace)" }
    if ($ok) { Write-Host "PASS  $title (exit $code, activations $($script:activations))" -ForegroundColor Green; return }
    $script:failed++
    Write-Host "FAIL  $title (exit $code, activations $($script:activations), activated at $($script:activatedAt), clock $($script:clock))" -ForegroundColor Red
    if ($crash) { Write-Host "  exception: $crash" }
    Write-Host '  last log lines (waiting = failed readiness condition; a stop shows the reason and script lines):'
    $script:said | Select-Object -Last 8 | ForEach-Object { Write-Host "    $_" }
    Write-Host '  messages sent:'
    $script:sent | Select-Object -Last 6 | ForEach-Object { Write-Host "    $_" }
}
$summary = [ordered]@{}; $notified = @{}; $serviceStarts = @{}

Scenario 'ready early: nothing before 09:25, then the service starts once at 09:25 and notifies' @{} {
    param($c) $c -eq 0 -and $activations -eq 1 -and $activatedAt -ge [datetime]'2026-12-02 09:25' -and $activatedAt -lt [datetime]'2026-12-02 09:26' -and (SentOnce 'Paper trading ACTIVATED') -and -not ($sent -match 'MANUAL') }
Scenario 'readiness reached at 09:27: starts at once, not later and never before 09:25' @{ readyAt = [datetime]'2026-12-02 09:27' } {
    param($c) $c -eq 0 -and $activations -eq 1 -and $activatedAt -ge [datetime]'2026-12-02 09:27' -and $activatedAt -lt [datetime]'2026-12-02 09:28' -and (SentOnce 'Paper trading ACTIVATED') }
Scenario 'ActivateFrom before 09:25 is refused (no earlier start)' @{ ActivateFrom = '09:20' } {
    param($c) $c -eq 1 -and $activations -eq 0 -and $sent.Count -eq 1 -and (SentOnce 'stopped: ActivateFrom must be between 09:25 and 09:30') }
Scenario 'ActivateFrom at or after 09:30 is refused (09:25 start is the approved one)' @{ ActivateFrom = '09:30' } {
    param($c) $c -eq 1 -and $activations -eq 0 -and $sent.Count -eq 1 -and (SentOnce 'stopped: ActivateFrom must be between 09:25 and 09:30') }
Scenario 'temporary readiness failure recovers; warnings rate limited' @{ readyAt = [datetime]'2026-12-02 10:50' } {
    param($c) $c -eq 0 -and $activations -eq 1 -and $activatedAt -ge [datetime]'2026-12-02 10:50' -and @($sent -match 'DELAYED.*only 12 of 20 verified bars').Count -eq 3 -and (SentOnce 'Paper trading ACTIVATED') }
Scenario 'late login is reminded, then activates' @{ tokenAt = [datetime]'2026-12-02 09:50' } {
    param($c) $c -eq 0 -and $activations -eq 1 -and $activatedAt -ge [datetime]'2026-12-02 09:50' -and @($sent -match 'waiting for your FlatTrade login').Count -eq 3 -and (SentOnce 'Paper trading ACTIVATED') }
Scenario 'wrong configuration stops without activating' @{ configProblem = 'X: lots 3' } {
    param($c) $c -eq 1 -and $activations -eq 0 -and $sent.Count -eq 1 -and (SentOnce 'stopped: X: lots 3') }
Scenario 'unverified static IP stops without activating' @{ egressBad = $true } {
    param($c) $c -eq 1 -and $activations -eq 0 -and $sent.Count -eq 1 -and (SentOnce 'stopped: Host static IP \(TrueIP\) is not verified') }
Scenario 'open position from an earlier session stops without activating' @{ open = @('position'); enabled = $true } {
    param($c) $c -eq 1 -and $activations -eq 0 -and $sent.Count -eq 1 -and (SentOnce 'stopped: ledger shows 1 open/unresolved position') }
Scenario 'deadline abandons without activating' @{ readyAt = [datetime]'2026-12-02 23:00' } {
    param($c) $c -eq 2 -and $activations -eq 0 -and $clock -lt [datetime]'2026-12-02 14:31' -and (SentOnce 'ABANDONED at 14:30.*only 12 of 20 verified bars') -and -not ($sent -match 'MANUAL') }
Scenario 'start after the deadline does not activate' @{ clock = [datetime]'2026-12-02 14:40' } {
    param($c) $c -eq 2 -and $activations -eq 0 -and $sent.Count -eq 1 -and (SentOnce 'ABANDONED at 14:30') }
Scenario 'deadline after the entry cutoff is refused' @{ LatestActivation = '15:30' } {
    param($c) $c -eq 1 -and $activations -eq 0 -and $sent.Count -eq 1 -and (SentOnce 'stopped: LatestActivation must be after 09:30') }
Scenario 'already active session is left alone' @{ clock = [datetime]'2026-12-02 11:00'; enabled = $true; running = $true } {
    param($c) $c -eq 0 -and $activations -eq 0 -and $sent.Count -eq 0 -and [bool]($said -match 'already running and healthy') }
Scenario 'setting left on, service running: confirmed, not restarted' @{ enabled = $true; running = $true } {
    param($c) $c -eq 0 -and $activations -eq 0 -and (SentOnce 'already ACTIVE') -and -not ($sent -match 'MANUAL') }
Scenario 'setting left on, service stopped, clean ledger: starts after readiness, from 09:25' @{ enabled = $true } {
    param($c) $c -eq 0 -and $activations -eq 1 -and $activatedAt -ge [datetime]'2026-12-02 09:25' -and $activatedAt -lt [datetime]'2026-12-02 09:26' -and (SentOnce 'Paper trading ACTIVATED') -and -not ($sent -match 'MANUAL') }

# duplicate invocation: another process holds the single-instance lock
$mutexName = 'Local\NiftySignalPaperStartTestHeld'
$holder = Start-Job -ScriptBlock { $m = New-Object System.Threading.Mutex($false, $args[0]); $null = $m.WaitOne(); 'held'; Start-Sleep -Seconds 60 } -ArgumentList $mutexName
while (-not (Receive-Job $holder -Keep)) { Start-Sleep -Milliseconds 200 }
Scenario 'duplicate invocation does nothing' @{} {
    param($c) $c -eq 0 -and $activations -eq 0 -and $sent.Count -eq 0 -and [bool]($said -match 'another startup run is already in progress') }
Stop-Job $holder; Remove-Job $holder -Force

Write-Host "$total scenario(s) run, $failed scenario(s) failed"
exit $failed
