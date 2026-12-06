<#
.SYNOPSIS
  PREPARED, NOT APPLIED (NSE Improvement Plan 2026-12-05, item 7.6): sets the NiftySignalExecution launch to 09:25 IST on weekdays.
.DESCRIPTION
  Dry run by default: prints the current state, what would change and the exact rollback command, and changes nothing. -Apply is required to touch the machine and must only be used inside an approved
  deployment window with explicit deployment approval (the live VM scheduler is not changed by development work). The 09:25 launch only PREPARES the service (recovery, reconciliation, strategy load);
  the strategies' own session rules still govern the first permitted entry.
  The Dashboard watches for this: ExecutionHealth:ExpectedStartIst = 09:25 and StartGraceSeconds = 300 (no Silent alert before 09:30 for a previous-day report; a start still missing after 09:30 alerts).
  Safety checks (all must pass before -Apply does anything):
    * the machine is on India Standard Time (the trigger time is the machine's local time);
    * the service exists;
    * no OTHER scheduled task already starts the service (a second launch task would double-start it): the check lists every task whose action mentions the service name.
  NSE holidays: there is no holiday calendar in the system. On a weekday exchange holiday the task still starts the service; it finds no Observer session, blocks entries and holds nothing, and the existing
  Observer "no session" alert fires (documented, unchanged behaviour). Crash and restart: the Windows service failure actions (restart after 10 s, 30 s, 60 s, set by the install scripts) apply to a
  Manual-start service as well; this script does not change them.
  ComputerName 'localhost' or '.' runs the checks on this machine without remoting.
.EXAMPLE
  .\Set-ExecutionLaunchSchedule.ps1 -ComputerName vm            # dry run
  .\Set-ExecutionLaunchSchedule.ps1 -ComputerName vm -Apply     # only with deployment approval
  # rollback (printed by the dry run with the real previous start mode):
  #   Unregister-ScheduledTask -TaskName NiftySignalExecution-Launch -Confirm:$false; Set-Service NiftySignalExecution -StartupType <previous>
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ComputerName,
    [string]$ServiceName = 'NiftySignalExecution',
    [string]$TaskName = 'NiftySignalExecution-Launch',
    [string]$LaunchTime = '09:25',
    [switch]$Apply
)
$ErrorActionPreference = 'Stop'
$local = $ComputerName -in @('localhost', '.', $env:COMPUTERNAME)

function Invoke-Target([scriptblock]$Block, [object[]]$Arguments) {
    if ($local) { & $Block @Arguments } else { Invoke-Command -ComputerName $ComputerName -ScriptBlock $Block -ArgumentList $Arguments }
}

$state = Invoke-Target {
    param($svc, $task)
    $paperStart = @(Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object {
            $_.Actions | Where-Object { ("$($_.Execute) $($_.Arguments)") -match 'Start-PaperSession' } } | ForEach-Object { $_.TaskName })
    $service = Get-CimInstance Win32_Service -Filter "Name='$svc'" -ErrorAction SilentlyContinue
    $launchers = @(Get-ScheduledTask -ErrorAction SilentlyContinue | Where-Object {
            $_.Actions | Where-Object { ("$($_.Execute) $($_.Arguments)") -match [regex]::Escape($svc) } } | ForEach-Object { $_.TaskName })
    [pscustomobject]@{
        TimeZone  = (Get-TimeZone).Id
        Service   = if ($service) { [pscustomobject]@{ Name = $service.Name; StartMode = $service.StartMode; State = $service.State } } else { $null }
        Launchers = $launchers
        PaperStart = $paperStart
    }
} @($ServiceName, $TaskName)

Write-Host "Machine time zone: $($state.TimeZone)"
if ($state.TimeZone -ne 'India Standard Time') { throw "The machine is not on India Standard Time ($($state.TimeZone)); a $LaunchTime trigger would not be 09:25 IST. Not proceeding." }
if ($state.Service) { Write-Host ("Service: {0} StartMode={1} State={2}" -f $state.Service.Name, $state.Service.StartMode, $state.Service.State) } else { Write-Warning "Service $ServiceName does not exist on this machine." }
Write-Host ("Scheduled tasks that already start the service: " + $(if ($state.Launchers.Count) { $state.Launchers -join ', ' } else { 'none' }))
Write-Host ("Existing paper-start task(s) (Start-PaperSession.ps1): " + $(if ($state.PaperStart.Count) { $state.PaperStart -join ', ' } else { 'none' }) + ' -- complementary, NOT replaced: it starts Dashboard/Host/Observer if stopped, waits for the login and activates paper Execution from 09:30; it does not start the Execution service before activation.')
$others = @($state.Launchers | Where-Object { $_ -ne $TaskName })
if ($others.Count) { Write-Warning "Other task(s) already launch the service ($($others -join ', ')): remove or disable them first, otherwise the service would be started twice." }

$previous = if ($state.Service) { $state.Service.StartMode } else { 'Automatic' }
Write-Host "Planned: service $ServiceName StartMode Manual; task $TaskName starts it Mon-Fri at $LaunchTime IST (exchange holidays are not known to the system)."
Write-Host "Rollback: Unregister-ScheduledTask -TaskName $TaskName -Confirm:`$false; Set-Service $ServiceName -StartupType $previous"
if (-not $Apply) { Write-Host 'DRY RUN: nothing changed. Re-run with -Apply inside an approved deployment window.' -ForegroundColor Yellow; return }
if (-not $state.Service) { throw "Service $ServiceName does not exist: not applying." }
if ($others.Count) { throw "Another scheduled task launches the service ($($others -join ', ')): not applying (duplicate launch)." }

Invoke-Target {
    param($svc, $task, $at)
    Set-Service -Name $svc -StartupType Manual
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -Command Start-Service -Name $svc"
    $trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek Monday, Tuesday, Wednesday, Thursday, Friday -At $at
    Register-ScheduledTask -TaskName $task -Action $action -Trigger $trigger -RunLevel Highest -Force | Out-Null
} @($ServiceName, $TaskName, $LaunchTime)
Write-Host "Applied: $TaskName at $LaunchTime IST Mon-Fri." -ForegroundColor Green
