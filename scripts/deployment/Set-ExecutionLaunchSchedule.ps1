<#
.SYNOPSIS
  PREPARED, NOT APPLIED (NSE Improvement Plan 2026-12-05, item 7.6): sets the NiftySignalExecution launch to 09:25 IST on trading days.
.DESCRIPTION
  Dry run by default: prints what would change and changes nothing. -Apply is required to touch the VM and must only be used inside an approved deployment
  window with explicit deployment approval (the live VM scheduler is not changed by development work). The 09:25 launch only PREPARES the service
  (recovery, reconciliation, strategy load); the strategies' own session rules still govern the first permitted entry.
  The Dashboard watches for this: ExecutionHealth:ExpectedStartIst = 09:25 and StartGraceSeconds = 300 (no Silent alert before 09:30 for a previous-day report;
  a start still missing after 09:30 alerts).
  Verifies the VM timezone first: the trigger time is interpreted in the VM's local time, so the VM must be on IST (India Standard Time).
.EXAMPLE
  .\Set-ExecutionLaunchSchedule.ps1 -ComputerName vm            # dry run
  .\Set-ExecutionLaunchSchedule.ps1 -ComputerName vm -Apply     # only with deployment approval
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

$state = Invoke-Command -ComputerName $ComputerName -ScriptBlock {
    param($svc, $task)
    [pscustomobject]@{
        TimeZone = (Get-TimeZone).Id
        Service  = (Get-CimInstance Win32_Service -Filter "Name='$svc'" | Select-Object Name, StartMode, State)
        Task     = (Get-ScheduledTask -TaskName $task -ErrorAction SilentlyContinue | Select-Object TaskName, State)
    }
} -ArgumentList $ServiceName, $TaskName

Write-Host "VM time zone: $($state.TimeZone)"
if ($state.TimeZone -ne 'India Standard Time') { throw "The VM is not on India Standard Time ($($state.TimeZone)); a $LaunchTime trigger would not be 09:25 IST. Not proceeding." }
Write-Host ("Service: " + ($state.Service | Out-String).Trim())
Write-Host ("Existing launch task: " + ($(if ($state.Task) { $state.Task.State } else { 'none' })))
Write-Host "Planned: service $ServiceName StartMode Manual; task $TaskName starts it Mon-Fri at $LaunchTime IST; the service is not started by anything earlier."
if (-not $Apply) { Write-Host 'DRY RUN: nothing changed. Re-run with -Apply inside an approved deployment window.' -ForegroundColor Yellow; return }

Invoke-Command -ComputerName $ComputerName -ScriptBlock {
    param($svc, $task, $at)
    Set-Service -Name $svc -StartupType Manual
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -Command Start-Service -Name $svc"
    $trigger = New-ScheduledTaskTrigger -Weekly -DaysOfWeek Monday, Tuesday, Wednesday, Thursday, Friday -At $at
    Register-ScheduledTask -TaskName $task -Action $action -Trigger $trigger -RunLevel Highest -Force | Out-Null
} -ArgumentList $ServiceName, $TaskName, $LaunchTime
Write-Host "Applied: $TaskName at $LaunchTime IST Mon-Fri. NSE holidays: the service itself stays idle on a non-session day." -ForegroundColor Green
