# Turns PAPER execution on or off and restarts only NiftySignalExecution. Run by the owner in an ELEVATED PowerShell.
# It changes one value (Execution:Enabled) and never prints the settings file.
# No setting here can place a real order.
#   -NonInteractivePaper (only with -State On): no typed confirmation. For Start-PaperSession.ps1 after its readiness checks.
#   It never restarts a service that is already running with Execution on. Manual use without the switch is unchanged.
#Requires -RunAsAdministrator
param([Parameter(Mandatory = $true)][ValidateSet('On', 'Off')][string] $State, [switch] $NonInteractivePaper)
$ErrorActionPreference = 'Stop'
$file = 'D:\NiftySignal\app\Execution\appsettings.Local.json'

if ($NonInteractivePaper -and $State -ne 'On') { throw '-NonInteractivePaper is only for -State On: nothing changed' }

if ($State -eq 'On') {
    foreach ($service in 'postgresql-nse-prod', 'NiftySignalDashboard', 'NiftySignalHost', 'NiftySignalObserver') {
        if ((Get-Service $service).Status -ne 'Running') { throw "$service is not running: paper execution stays off" }
    }
    if ($NonInteractivePaper) {
        $time = (Get-Date).TimeOfDay
        if ((Get-TimeZone).Id -ne 'India Standard Time' -or (Get-Date).DayOfWeek -in 'Saturday', 'Sunday' -or
            $time -lt [timespan]'09:25' -or $time -ge [timespan]'15:00') { throw 'outside the automatic activation window (weekday, 09:25 to 15:00 IST; entries are held to 09:30 by Execution:EntryNotBefore): nothing changed' }
        $current = [IO.File]::ReadAllText($file) | ConvertFrom-Json
        if ($current.Execution.Enabled -eq $true) {
            if ((Get-Service NiftySignalExecution).Status -eq 'Running') { Write-Host 'Execution is already on and running: nothing changed'; exit 0 }
        }
    }
    elseif ((Read-Host 'All Monday activation checks passed? Type PASSED') -cne 'PASSED') { throw 'not confirmed: nothing changed' }
}
else {
    if ((Read-Host 'Disabling stops all exits. Dashboard shows no open paper position? Type FLAT') -cne 'FLAT') { throw 'not confirmed: nothing changed' }
}

$settings = [IO.File]::ReadAllText($file) | ConvertFrom-Json
if ($null -eq $settings.Execution -or $settings.Execution.PSObject.Properties.Name -notcontains 'Enabled') { throw 'Execution:Enabled was not found: nothing changed' }
$settings.Execution.Enabled = ($State -eq 'On')
$text = $settings | ConvertTo-Json -Depth 20
if (($text | ConvertFrom-Json).Execution.Enabled -ne ($State -eq 'On')) { throw 'the new settings did not verify: nothing changed' }
# written in place, so the file keeps its restricted permissions
[IO.File]::WriteAllText($file, $text, (New-Object Text.UTF8Encoding $false))
Write-Host "Execution:Enabled is now $($settings.Execution.Enabled)"

$since = Get-Date
Restart-Service NiftySignalExecution
Start-Sleep -Seconds 15
Get-Service NiftySignalExecution
$log = Get-ChildItem 'D:\NiftySignal\app\Execution\logs\*.log' | Where-Object LastWriteTime -ge $since.AddSeconds(-5)
$log | ForEach-Object { Get-Content $_.FullName -Tail 60 } |
    Select-String 'Build identity|Strategy |ownership|is disabled|reconciled|\[(ERR|FTL|WRN)\]'
