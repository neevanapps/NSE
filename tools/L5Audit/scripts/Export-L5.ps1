# Read-only Level-5 audit export from the production cluster (5433) into ..\raw. Run it yourself after the session close; nothing is changed.
$ErrorActionPreference = 'Stop'
$now = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([DateTimeOffset]::UtcNow, 'India Standard Time')
if ($now.DayOfWeek -notin 'Saturday', 'Sunday' -and $now.TimeOfDay -ge [TimeSpan]'09:00' -and $now.TimeOfDay -lt [TimeSpan]'15:45') {
    throw "Trading session may be running ($($now.ToString('HH:mm')) IST). Run after 15:45."
}
$raw = Join-Path (Split-Path $PSScriptRoot -Parent) 'raw'
New-Item -ItemType Directory -Force $raw | Out-Null
$psql = 'C:\Program Files\PostgreSQL\18\bin\psql.exe'
$env:PGOPTIONS = '-c default_transaction_read_only=on -c statement_timeout=600000 -c lock_timeout=2000'
$env:PGCLIENTENCODING = 'UTF8'
Push-Location $raw
try {
    & $psql -X -h 127.0.0.1 -p 5433 -U postgres -d postgres -v ON_ERROR_STOP=1 -f (Join-Path $PSScriptRoot 'export-l5.sql')
    if ($LASTEXITCODE -ne 0) { throw "psql failed with exit code $LASTEXITCODE" }
    Get-ChildItem $raw -Filter *.csv | Select-Object Name, Length | Format-Table -AutoSize
    Write-Host 'Export complete.'
}
finally {
    Pop-Location
    Remove-Item Env:PGOPTIONS, Env:PGCLIENTENCODING -ErrorAction SilentlyContinue
}
