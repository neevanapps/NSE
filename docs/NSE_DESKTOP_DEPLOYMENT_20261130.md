# Desktop runbook and checklist: paper session of Monday 30 November 2026

**Prepared, not executed.** No service, database, configuration, power setting or credential was changed. Paper only;
real money NO-GO. The desktop is the primary environment; no VM deployment. Supersedes
`NSE_OWNER_DEPLOYMENT_CHECKLIST_2026-11-27.md` for this machine. Companions:
[database](NSE_DESKTOP_DATABASE_20261130.md), [integration and readiness](NSE_DESKTOP_READINESS_20261130.md).

Rules: every step is run by the owner, in elevated PowerShell, one block at a time, outside weekdays 08:00-15:45
except section 9. Stop at the first failed check. `deploy.ps1 -Target Local` is **not used**: it starts Host and
Dashboard immediately and takes no backup in the local path.

## 1. Current inventory (owner-reported 28 Nov)

| Item | State |
|---|---|
| `NiftySignalHost`, `NiftySignalDashboard` | LocalSystem, Manual, Stopped; binaries under `D:\Projects\NSE\deploy` (dated 3-7 Sep: **not usable for Monday**) |
| Their recovery actions | reset 86,400 s; restart after 10 s, 30 s, then 60 s. **Retain** |
| `NiftySignalObserver`, `NiftySignalExecution` | not present |
| `postgresql-x64-18` | Running, Automatic, NetworkService, port 5432 on all addresses |
| Ports 5433, 54340 | no listener; scratch stopped, `D:\perf-scratch\pg` untouched |
| Runtimes | .NET / ASP.NET Core / Desktop 10.0.15 present: install nothing |
| Power | Balanced; AC sleep and hibernate never; hybrid sleep on; DC sleep 600 s. No change |
| TrueIP | desktop proxy request returned `2600:3c16:e001:3d::513` = expected. Not Flattrade acceptance |
| Proxy password | not provisioned |

## 2. Preflight (read-only)

```powershell
Get-CimInstance Win32_Service -Filter "Name LIKE 'NiftySignal%' OR Name LIKE 'postgres%'" | Format-List Name,State,StartMode,StartName,PathName
```
```powershell
sc.exe qfailureflag NiftySignalHost
```
```powershell
sc.exe qfailureflag NiftySignalDashboard
```
```powershell
Get-PSDrive C,D | Select-Object Name,@{n='FreeGB';e={[int]($_.Free/1GB)}}; "{0:N1} GB RAM available" -f ((Get-CimInstance Win32_OperatingSystem).FreePhysicalMemory/1MB)
```

Disk topology and database checks: database document sections 1.5 and 3.

### Recovery semantics

| Event | Restarted by Windows? |
|---|---|
| Process terminates unexpectedly (crash, kill) | yes, existing actions |
| Service stops itself reporting an error code | only if the failure flag is TRUE |
| Clean stop (exit code 0), manual stop | never |
| Host fatal exception: caught and logged in `Program.cs`, no exit code set | **treat as not restarted**; a failure before the service has started is a failed start |
| Host with no valid broker token | stays Running, never ingests: restart after login |
| Dashboard unhandled exception | process terminates: restarted |
| Observer, Execution fatal exception | set exit code 1; whether Windows acts on it is untested |

The flag matters only for the second row. If the two queries show FALSE, leave it unless you decide otherwise
(`sc.exe failureflag <name> 1`). No application-level recovery is added. None of this was tested on the machine: watch
logs, panels and alerts, not service state.

## 3. Release artifacts

Source: the final approved commit of the merged branch (readiness document), checked out at `D:\NiftySignal\source`,
build and full tests passed. Record the 40-character SHA.

```powershell
Set-Location D:\NiftySignal\source; if(git status --porcelain){ throw 'not clean' }; git rev-parse HEAD
```
```powershell
Set-Location D:\NiftySignal\source; $sha=git rev-parse HEAD; $br=git rev-parse --abbrev-ref HEAD; $utc=[DateTimeOffset]::UtcNow.ToString('O'); foreach($p in @(@('NiftySignal.Host','Host'),@('NiftySignal.Observer','Observer'),@('NiftySignal.ExecutionService','Execution'),@('NiftySignal.Dashboard','Dashboard'))){ $o="D:\NiftySignal\deployment\$sha\$($p[1])"; dotnet publish $p[0] -c Release -o $o --nologo "-p:SourceBranch=$br" "-p:CommitSha=$sha" "-p:BuildUtc=$utc"; if($LASTEXITCODE){ throw "publish failed: $($p[0])" }; Remove-Item "$o\appsettings.Local.json" -ErrorAction SilentlyContinue }
```
```powershell
$r="D:\NiftySignal\deployment\$(git -C D:\NiftySignal\source rev-parse HEAD)"; Get-ChildItem $r -Recurse -File | Get-FileHash | Select-Object Hash,@{n='File';e={$_.Path.Substring($r.Length+1)}} | Export-Csv "$r.sha256.csv" -NoTypeInformation
```

Check that `Execution` contains `paper-engine-v2-strategies\execution-service` with five files, four enabled
(`TOTAL_ACTIVITY_5_10`, `TOTAL_ACTIVITY_5_10_AVG5`, `TOTAL_VOTE_5_OF_6`, `TOTAL_VOTE_5_OF_6_AVG5`) and
`TOTAL_VOTE_4_OF_6` disabled. Check that `Dashboard\appsettings.json` carries the release's `Serilog` section (file log
`logs/niftysignal-dashboard-.log`); at the rehearsal that file and the Host startup log must appear, and a screenshot
capture, if enabled, covers four grids.

## 4. Backups before any change

```powershell
New-Item -ItemType Directory -Force D:\NiftySignal\backups\services,D:\NiftySignal\backups\config,D:\NiftySignal\backups\app
```

Restrict `D:\NiftySignal\backups` first (database document section 6), then:

```powershell
foreach($s in 'NiftySignalHost','NiftySignalDashboard'){ reg export "HKLM\SYSTEM\CurrentControlSet\Services\$s" "D:\NiftySignal\backups\services\$s.reg" /y; sc.exe qfailure $s | Out-File "D:\NiftySignal\backups\services\$s.recovery.txt"; sc.exe qfailureflag $s | Out-File -Append "D:\NiftySignal\backups\services\$s.recovery.txt"; (Get-CimInstance Win32_Service -Filter "Name='$s'").PathName | Out-File "D:\NiftySignal\backups\services\$s.path.txt" }
```
```powershell
robocopy D:\Projects\NSE\deploy D:\NiftySignal\backups\app\deploy-september /E /R:1 /W:1 /XD logs .playwright-browsers /XF appsettings.Local.json
```
```powershell
foreach($s in 'Host','Dashboard'){ Copy-Item "D:\Projects\NSE\deploy\NiftySignal.$s\appsettings.Local.json" "D:\NiftySignal\backups\config\$s.appsettings.Local.json"; if((Get-FileHash "D:\Projects\NSE\deploy\NiftySignal.$s\appsettings.Local.json").Hash -ne (Get-FileHash "D:\NiftySignal\backups\config\$s.appsettings.Local.json").Hash){ throw "$s settings backup differs" } }
```

`D:\Projects\NSE` is only read. Database provisioning, migration and its verified backup: database document sections
5 and 6, completed **before** section 5 below.

## 5. Install

Folders. Services run as LocalSystem, so ordinary users get read and traverse only:

```powershell
New-Item -ItemType Directory -Force D:\NiftySignal\app\Host,D:\NiftySignal\app\Observer,D:\NiftySignal\app\Execution,D:\NiftySignal\app\Dashboard
```
```powershell
icacls D:\NiftySignal\app /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX'
```
```powershell
(Get-Acl D:\NiftySignal\app).Access | Select-Object IdentityReference,FileSystemRights,IsInherited
```

Pass: only SYSTEM, Administrators (full) and Users (read and execute). Remove any other explicit entry with
`icacls D:\NiftySignal\app /remove:g "<identity>"`.

Copy and verify (first install; for a later one stop services and copy `app` to `backups\app\<stamp>` first):

```powershell
$sha=git -C D:\NiftySignal\source rev-parse HEAD; foreach($n in 'Host','Observer','Execution','Dashboard'){ robocopy "D:\NiftySignal\deployment\$sha\$n" "D:\NiftySignal\app\$n" /E /R:1 /W:1 | Out-Null; if($LASTEXITCODE -ge 8){ throw "copy failed: $n" } }; Import-Csv "D:\NiftySignal\deployment\$sha.sha256.csv" | Where-Object { (Get-FileHash "D:\NiftySignal\app\$($_.File)").Hash -ne $_.Hash }
```

Pass: no output.

Move the two existing services (stopped; failure actions are stored separately and are kept):

```powershell
sc.exe config NiftySignalHost binPath= D:\NiftySignal\app\Host\NiftySignal.Host.exe
```
```powershell
sc.exe config NiftySignalDashboard binPath= D:\NiftySignal\app\Dashboard\NiftySignal.Dashboard.exe
```
```powershell
foreach($s in 'NiftySignalHost','NiftySignalDashboard'){ (Get-CimInstance Win32_Service -Filter "Name='$s'").PathName; sc.exe qfailure $s; sc.exe qfailureflag $s }
```

Pass: new paths; recovery output identical to the saved file.

Register the new services (manual start, not started):

```powershell
D:\NiftySignal\source\tools\Install-ObserverService.ps1 -InstallDir D:\NiftySignal\app\Observer
```
```powershell
D:\NiftySignal\source\tools\Install-ExecutionService.ps1 -InstallDir D:\NiftySignal\app\Execution
```

The scripts set restart after 5, 5, 30 s with the failure flag on. Recommended: align with the approved delays (the
flag stays on):

```powershell
foreach($s in 'NiftySignalObserver','NiftySignalExecution'){ sc.exe failure $s reset= 86400 actions= restart/10000/restart/30000/restart/60000 }
```

No service dependencies are added. Order is manual (section 8): a Host or Observer started before PostgreSQL fails.

## 6. Configuration and secrets

Each file is `appsettings.Local.json` beside the executable; it overrides everything else, including environment
variables. Create **new** files from this table; take only the keys you still need from the September files (login,
Telegram), and point every connection string at `Host=127.0.0.1;Port=5433`.

| Service (DB login) | Keys |
|---|---|
| Host (`nse_host`) | `ConnectionStrings:NiftySignalDb` (database `niftysignal`); `DashboardPush:HubUrl`; `Adaptive:Observer:Process=Separate`; `Adaptive:Top5Microstructure:Enabled`/`OptionsEnabled=true`; `PaperEngineV2:Enabled=false`; `Trading:PaperLive:Enabled=false`; `FlatTrade` with `Proxy`; `Telegram` |
| Observer (`nse_observer`) | same connection key with its login; every `Adaptive:*`, `Pricing:*`, `DashboardPush:*` value identical to the Host. No broker or proxy keys |
| Execution (`nse_execution`) | both connection strings (`TradingPaperLive`: database `niftysignal_trading`); `Telegram`; `Execution:Enabled`. No broker or proxy keys |
| Dashboard (`nse_dashboard`) | both connection strings; existing login settings; `FlatTrade` with the same `Proxy`; `Telegram`; `ExecutionHealth:Required=true` |

Top-5 ships off; `true` follows the 27 November checklist, confirm it is still your decision. Do not set
`Adaptive:Clock:Mode` (default is the fixed 13,650 clock). Leave `Replay` absent.

Restrict each file **before** typing secrets into it (create it empty, reset explicit entries, grant only SYSTEM and
Administrators):

```powershell
foreach($n in 'Host','Observer','Execution','Dashboard'){ $f="D:\NiftySignal\app\$n\appsettings.Local.json"; if(-not (Test-Path $f)){ Set-Content $f '{ }' }; icacls $f /reset; icacls $f /inheritance:r /grant:r '*S-1-5-18:(F)' '*S-1-5-32-544:(F)'; icacls $f /setowner '*S-1-5-32-544' }
```
```powershell
foreach($n in 'Host','Observer','Execution','Dashboard'){ "$n"; (Get-Acl "D:\NiftySignal\app\$n\appsettings.Local.json").Access | Select-Object IdentityReference,FileSystemRights,IsInherited | Format-Table -HideTableHeaders }
```

Pass: exactly SYSTEM and Administrators, `IsInherited` False. Folder traversal is unaffected. Then edit (elevated
editor; nothing reaches command history or process arguments); repeat for each folder:

```powershell
Start-Process notepad.exe D:\NiftySignal\app\Host\appsettings.Local.json -Verb RunAs
```

TrueIP block inside `FlatTrade` for Host and Dashboard, identical in both: `"Proxy": { "Enabled": true, "Scheme":
"http", "Host": "ipv6-mumbai.trueip.in", "Port": 11299, "Username": "<proxy-username: from the TrueIP account>", "Password": "<typed by you>",
"ExpectedEgressIp": "2600:3c16:e001:3d::513" }` (examples in `docs/examples/`). Re-run the ACL listing after editing.

Exposure, accepted by choosing this mechanism: the passwords are **plaintext at rest** (Administrators and SYSTEM, and
anything that copies the files, such as a disk image); with scheme `http` the **proxy username and password cross the
network to TrueIP unencrypted** (finding F82; broker traffic itself stays TLS). Never put them in Git, an artifact, a
command, a log or a message.

Check that the files parse, without printing them:

```powershell
. D:\NiftySignal\source\tools\DeploymentSafety.ps1; foreach($n in 'Host','Observer','Execution','Dashboard'){ try { $null=ConvertFrom-SettingsJson -Text (Get-Content "D:\NiftySignal\app\$n\appsettings.Local.json" -Raw); "$n ok" } catch { "$n UNREADABLE" } }
```
```powershell
. D:\NiftySignal\source\tools\DeploymentSafety.ps1; foreach($n in 'Host','Observer','Execution','Dashboard'){ $j=ConvertFrom-SettingsJson -Text (Get-Content "D:\NiftySignal\app\$n\appsettings.Local.json" -Raw); foreach($c in $j.ConnectionStrings.PSObject.Properties){ "$n $($c.Name): " + ((($c.Value -split ';') -match '^\s*(Host|Server|Port|Database|Username|User ID)\s*=') -join ';') } }
```

Pass: every line shows 127.0.0.1, 5433, the right database and login.

Dashboard screenshots (optional; downloads Chromium from the internet, needs your approval):

```powershell
D:\NiftySignal\app\Dashboard\NiftySignal.Dashboard.exe --install-screenshot-browser
```

## 7. Disable obsolete paths

Host: `Adaptive:Observer:Process=Separate`, `PaperEngineV2:Enabled=false`, `Trading:PaperLive:Enabled=false` (the Host
refuses to start otherwise when Separate). The legacy in-Host paper engines are not called in this build. The
September services must never run beside the new ones (same service names, now repointed). VM: powered off and not
started; if it is ever started, its Host must be disabled first.

## 8. Weekend start-up rehearsal (needs your approval)

Outside weekday market hours the Host waits and does not log in or open the feed. Host and Dashboard do contact
TrueIP and `ifconfig.co`; configured Telegram settings can send real messages. No Flattrade contact: do not use the
login panel.

```powershell
Start-Service postgresql-nse-prod; Start-Service NiftySignalDashboard
```
```powershell
Start-Service NiftySignalHost
```
```powershell
Start-Service NiftySignalObserver
```
```powershell
Start-Service NiftySignalExecution
```

Order for activation: set `Execution:Enabled=true` before this start only after the database checks passed (first ever
start may use `false`; then change it, still on the weekend, and restart Host, Observer, Execution, Dashboard).

| Check | Pass |
|---|---|
| Each log | `Build identity` with the release SHA; no `permission denied`, no migration applied |
| Panel | Dashboard and Host "Egress verified", no settings-difference badge |
| Host log | "Outside market hours"; no Observer, Paper Engine V2 or paper-live start |
| Observer log | takes ownership; no error loop |
| Execution log | four `ENABLED`, `TOTAL_VOTE_4_OF_6` disabled, warm-up 20 bars, `Execution ownership taken with epoch N` |
| Dashboard | two paper grids with four rows each; no database errors |
| Ledger | one `pev2_execution_state` row with a fresh heartbeat |
| Connections | `SELECT usename, count(*) FROM pg_stat_activity GROUP BY 1;` well under 100 |

Optional proof of fail-closed behaviour: wrong `ExpectedEgressIp` (`2001:db8::1`) in both files, restart Dashboard and
Host: panel "IP mismatch / Broker blocked". Restore, restart, "Egress verified".

**Flattrade connectivity test: only after separate authorization.** One Dashboard login and one read-only quote or
scrip search. It replaces any other Flattrade session. No order is placed, modified or cancelled, ever.

After the rehearsal stop the four services. Start types stay Manual for Monday.

## 9. Monday 30 November (IST)

| Time | Step | Pass / otherwise |
|---|---|---|
| 07:30 | Windows: no pending restart, updates paused for the day, UPS on mains, network up, `w32tm /query /status` | synced |
| 07:35 | Disk and RAM (section 2); scratch stopped (only after its replay evidence is confirmed preserved, readiness section 3), no replay, tests or research queries | 60 GB+ free, 8 GB+ RAM |
| 07:40 | `Get-Service postgresql-nse-prod`; connection check (section 6 output unchanged) | Running on 5433 |
| 07:40 | Service paths (section 2 query) | all four under `D:\NiftySignal\app` |
| 07:45 | VM powered off; no other tool logged in to Flattrade; portal shows static IP `2600:3c16:e001:3d::513` (view only) | else no session |
| 07:50 | Proxy blocks identical (panel badge confirms after start) | |
| 07:55 | `Start-Service NiftySignalDashboard` | "Egress verified" |
| 08:00 | Log in through the Dashboard (the day's Flattrade contact) | token saved, no auth error |
| 08:05 | `Start-Service NiftySignalHost` (after the login; if already running, `Restart-Service`) | "Egress verified" |
| 08:10 | `Start-Service NiftySignalObserver` | ownership; "fixed-clock history seeded" for about 30 days well before 09:15 |
| 08:15 | `Start-Service NiftySignalExecution` | four enabled, ownership epoch |
| 08:15 | Telegram: an ingestion or test message arrives (a test message is your decision) | |
| 08:45-09:00 | Host resolves instruments, "Starting FlatTrade feed with N subscriptions", WebSocket stays connected | no repeated connection alerts |
| 09:15 | Observer first live start | **no** "required frozen discovery sessions missing"; otherwise stop Execution and Observer: no paper session |
| 09:16 | Ticks persisting (`SELECT max("ReceivedAt") FROM ticks;` moves) | seconds old |
| 09:20-09:40 | Futures bars of 13,650 complete; Dashboard grids advance; Greek Day baseline shown; 09:30 residual anchor | no lasting "Entries blocked: observer processing" |
| after 20 bars | Strategies eligible | exactly four |
| first hour, then hourly | RAM, disk, connections, log errors, heartbeat age, Telegram | |
| mid-session | Reconnect or egress alerts: new broker calls stop 15 min after the last good check, at once on a mismatch; a confirmed mismatch closes the feed. **Never remove the proxy** | stop the session instead |
| 15:00 / 15:08 / 15:10 | entry cutoff, liquidation start, deadline | |
| 15:15 | no open paper position; any `UNRESOLVED` (from 15:25) recorded, no fill invented | |
| 15:35 | feed stops; Observer closes the session | |
| 15:45+ | backup (database document section 6), collect logs, record row counts and sizes, stop services | |

Restarting a service mid-session is the recovery path; do not change limits or strategy settings during the session.

## 10. Rollback

| What | How |
|---|---|
| Stop everything | `Stop-Service NiftySignalExecution, NiftySignalObserver, NiftySignalHost, NiftySignalDashboard` (check open paper positions first) |
| New services | `Set-Service NiftySignalExecution -StartupType Disabled`, same for Observer |
| Executable paths | `sc.exe config NiftySignalHost binPath= <value in backups\services\NiftySignalHost.path.txt>`; same for Dashboard; verify recovery output |
| Binaries (later releases) | services stopped, copy `backups\app\<stamp>` back, verify hashes |
| Configuration | restore from `backups\config`, re-apply the ACL commands |
| Database | database document section 6 |

The September binaries use their September configuration and databases and run old trading code: restoring paths
returns the machine to its previous registration, **not** to a usable Monday setup; do not start them. The safe
fallback for Monday is **no session**.
