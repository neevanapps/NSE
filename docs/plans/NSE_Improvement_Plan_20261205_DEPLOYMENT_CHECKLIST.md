# NSE release (final revision in the closing report): desktop deployment checklist (Windows desktop, `D:\NiftySignal`)

Production is the owner's Windows desktop. There is no VM. This replaces every earlier VM-based checklist. Nothing here has been executed: every command is for the owner, in the order given, after review. Candidate branch: `feature/nse-improvement-plan-20261205`. Paper/shadow only; live orders stay off. Contents of the release: Phase A (already deployed in Execution), Composite Market State Dashboard (shadow), calibration artifact v2, JSONL structured logs, the seven Improvement Plan items, ten paper strategies with the approved risk policy.

Not used, by design: `deploy.ps1 -Target Local` (it starts Host/Dashboard immediately and keeps no local backup) and `Set-ExecutionLaunchSchedule.ps1` (removed from the repository: it created a second launcher that bypassed the ledger-clean, readiness and Phase A checks of the existing task). The existing task `\NiftySignal Paper Start` stays the only launcher, unchanged.

## 0. Desktop facts this procedure relies on (read-only inspection, 2026-12-06)

| Item | Value |
|---|---|
| Install root | `D:\NiftySignal` (`app`, `backups`, `deployment`, `diagnostics`, `research`, `source`) |
| Services | `NiftySignalHost`, `NiftySignalObserver`, `NiftySignalDashboard`, `NiftySignalExecution` (Manual start); `postgresql-nse-prod` (Automatic; data `C:\NiftySignal\PostgreSQL\data`) |
| Program folders | `D:\NiftySignal\app\{Host,Observer,Dashboard,Execution}` |
| Strategy folder | `D:\NiftySignal\app\Execution\paper-engine-v2-strategies\execution-service` |
| Startup task | `\NiftySignal Paper Start` (08:00) runs the installed `D:\NiftySignal\deployment\rehearsal\Start-PaperSession.ps1`, which calls `rehearsal\Set-PaperExecution.ps1 -State On -NonInteractivePaper` |
| Baseline | mixed: Host/Observer/Dashboard `d035940`, Execution `5f33b21` (Phase A). This release replaces all four with one build. |
| Protected | every `appsettings.Local.json` (secrets, `Execution:Enabled`, SessionShutdown) and `D:\NiftySignal\backups`: never printed or overwritten; run backup commands elevated. |

Installed `appsettings.json` of a service equals the repository file minus the `SessionShutdown` block; the `Local` file overrides it. A package never contains `appsettings*.json` or strategy files; sections 3 and 5 handle those separately.

## 1. Preflight (elevated PowerShell, read-only)

```powershell
Get-CimInstance Win32_Service -Filter "Name like 'NiftySignal%' or Name='postgresql-nse-prod'" | Select-Object Name, StartMode, State, PathName
```
Expected: four NiftySignal services `Stopped`/`Manual` outside a session; PostgreSQL `Running`/`Auto`. Deploy outside 08:00-15:30 IST, on an evening or weekend.

```powershell
schtasks /query /tn "NiftySignal Paper Start" /v /fo list
```
Expected: one task running the installed script from `deployment\rehearsal`. Do not change it.

```powershell
Get-ChildItem 'D:\NiftySignal\app\Execution\paper-engine-v2-strategies\execution-service' -Filter *.json | ForEach-Object { $s = Get-Content -Raw $_.FullName | ConvertFrom-Json; [pscustomobject]@{ File=$_.Name; Id=$s.strategyId; Version=$s.version; Enabled=$s.enabled; Lots=$s.quantity.lots; Capital=$s.capital.virtualCapital; MaxTrades=$s.risk.maxDailyTrades; MaxLoss=$s.risk.maxDailyLoss; Sha256=(Get-FileHash $_.FullName).Hash.Substring(0,12) } } | Format-Table -AutoSize
```
Compare with `NSE_Release_Strategy_Reconciliation_20261207.md` (deployed 6 files, release 11). Any difference in lots/capital/limits: stop and decide with the owner. Confirm no open paper position (`Start-PaperSession.ps1 -CheckFlat`, read-only).

## 2. Backup (before any change)

```powershell
$stamp = Get-Date -Format 'yyyyMMdd-HHmm'; $b = "D:\NiftySignal\backups\pre-release-$stamp"; New-Item -ItemType Directory $b | Out-Null
Copy-Item D:\NiftySignal\app "$b\app" -Recurse              # includes every appsettings.Local.json: the backup is as protected as the source
Copy-Item D:\NiftySignal\deployment\rehearsal "$b\rehearsal" -Recurse
schtasks /query /tn "NiftySignal Paper Start" /xml > "$b\paper-start-task.xml"
```
Database: take the dump with the desktop's existing routine (`docs\NSE_DESKTOP_DEPLOYMENT_20261130.md`, "Backups before any change"). The release applies an additive migration (nullable futures-depth sidecar table) at first Host/Observer start, so a dump taken immediately before is mandatory. Keep `$b` for the rollback.

## 3. Build and approve the release package

1. Build from the final commit into `D:\NiftySignal\deployment\release-<short-commit>` with the project's existing release routine: Release publish of Host, Observer, Dashboard, Execution; `package.sha256.csv` with columns `"Hash","File"`, paths relative to `app`; **no** `appsettings*.json`, strategy files, `release-manifest.json` or `.ps1` inside the list.
2. Place the 11 strategy files of the same commit at `<package>\Execution\paper-engine-v2-strategies\execution-service`.
3. Generate the manifest (values are read from the files; the generator refuses a list that names the manifest or a startup script):
```powershell
cd <repo>\scripts\deployment
.\New-ReleaseManifest.ps1 -PackageDir D:\NiftySignal\deployment\release-<short-commit> -Commit <40-hex final commit> -Release 2026-12-07
```
Expected: `manifest written: ...\release-manifest.json` and `SHA-256 to pin as ReleaseManifestHash: <64 hex>`; exit 0; creates only `release-manifest.json` in the package folder. Review it: 11 strategies, 10 enabled, 2 lots, 50000, 20, 10000, five AVG5 parents, `paperOnly` true. (Mixed release, if ever needed: add `-ExecutionCommit <40-hex>`.)
4. Pin, in this order (no circular hash): package list, then manifest, then the pin. Edit the **repository copy** of `Start-PaperSession.ps1`: set `$ReleaseManifestHash` to the 64-hex value and `$ReleaseDir` to the package folder in the param defaults, so the existing task needs no argument change. The script and manifest are not in the hashed list, so editing the script never changes the pinned hash.

## 4. Targeted tests (owner-approved, isolated, no effect on production)

Both build a temporary folder under `%TEMP%`, delete it, need no elevation and touch no service, task or database.
```powershell
cd <repo>\scripts\deployment
.\Test-ReleaseManifest.ps1
```
Expected: `syntax Start-PaperSession.ps1 : 0 error(s)`, every case `PASS` (including the two circular-hash refusals), last line `NN case(s) run, 0 case(s) failed`, exit code 0.
```powershell
.\Test-PaperStart.ps1
```
Expected: all `PASS`, exit code 0. On any failure stop; do not install. (These could not be run in the development session: PowerShell execution is blocked there.)

## 5. Install (only after sections 1-4 are clean)

1. Stop, in order, and confirm `Stopped`: `Stop-Service NiftySignalExecution, NiftySignalDashboard, NiftySignalObserver, NiftySignalHost`. Never with an open position.
2. Copy program files from the package into `D:\NiftySignal\app\<Service>` (never `appsettings.Local.json`). For `appsettings.json` use the repository file of the release **minus the `SessionShutdown` block**; diff against the installed file first and keep anything that differs only by that block (the new Serilog JSON sinks and `Execution:EntryNotBefore` come from this file; verify with `Select-String EntryNotBefore D:\NiftySignal\app\Execution\appsettings.json`).
3. Strategy files: copy only the 11 files named in the manifest, file by file; nothing else may remain in the folder (the startup script stops on an extra file).
4. Dashboard, optional, in `Dashboard\appsettings.Local.json` (merge, do not replace): `"ExecutionHealth": { "ExpectedStartIst": "09:30", "StartGraceSeconds": 600 }` (reason: section 7, last bullet; optional).
5. Install the pinned script over `D:\NiftySignal\deployment\rehearsal\Start-PaperSession.ps1` (backup in `$b\rehearsal`). `Set-PaperExecution.ps1` stays as installed unless its hash differs from the repository copy; then compare before replacing.
6. Do not start services by hand. Optional read-only check after the next morning start: `.\Start-PaperSession.ps1 -CheckOnly` (elevated; starts nothing, sends nothing, activates nothing; exit 0 when all matches, 1 with the reasons printed).

## 6. Monday 7 Dec 2026

The existing 08:00 task starts Dashboard/Host/Observer, waits for the FlatTrade login, waits for readiness and, **from 09:25 IST** (`-ActivateFrom`, default 09:25), activates Execution through `Set-PaperExecution.ps1`. Owner: log in to FlatTrade on the Dashboard when asked; watch Telegram. Expected: the Execution service running from 09:25 when readiness already holds, otherwise as soon as it does; ten strategies loaded as `id@version` equal to the manifest; **no entry before 09:30 IST**. No production reliability is claimed before a real shadow session is observed.

## 7. How 09:25 start and "no entries before 09:30" are enforced

- Launcher: unchanged existing task and script. `Start-PaperSession.ps1` activates from `-ActivateFrom` (09:25; values outside 09:25-09:29 are refused); `Set-PaperExecution.ps1 -NonInteractivePaper` accepts 09:25-15:00 on weekdays. No second scheduler entry, so `Set-ExecutionLaunchSchedule.ps1` stays removed.
- Entry gate (new, in the Execution engine): `Execution:EntryNotBefore` = `09:30` in the shipped `Execution\appsettings.json`. Strategy files still allow entries from 09:20 (their hashes are unchanged); the engine refuses to create, mature or fill any entry before the gate, for all strategies, while exits and protection are never gated. `Start-PaperSession.ps1` refuses to start if the setting is missing, malformed or overridden earlier than 09:30 (so merge step 5.2 below must carry it).
- Readiness is **unchanged**: 20 verified bars, the Observer's 09:30 residual anchor, lag, ledger clean, three passes. If the anchor only exists after 09:30, activation happens when it does (shortly after 09:30); the 09:25 start then is not the binding constraint, and the engine gate costs nothing.
- Dashboard: default `ExpectedStartIst 09:25` + 300 s grace ends 09:30. If readiness completes only after 09:30, a short `Silent` alarm is possible; optional local override (section 5 step 4) `ExpectedStartIst 09:30`, `StartGraceSeconds 600` avoids it, and a genuine missed start (nothing by 09:40) still alarms.

## 8. Rollback (prepared, not executed)

```powershell
Stop-Service NiftySignalExecution, NiftySignalDashboard, NiftySignalObserver, NiftySignalHost
robocopy "$b\app" D:\NiftySignal\app /MIR /XF appsettings.Local.json
robocopy "$b\rehearsal" D:\NiftySignal\deployment\rehearsal /MIR
```
The strategy folder returns with the app copy (6 files). The task is unchanged; `$b\paper-start-task.xml` is its record. Database: the migration is additive; restore the section 2 dump only by owner decision. Research journals and Phase A recovery artifacts are never touched. After rollback repeat section 1 and do not activate Execution until the ledger is confirmed clean.

## 9. Known limitations

- PowerShell could not be run in the development session: script syntax and the manifest tests are validated only by the section 4 commands.
- Last full regression: `466c7cb` (3,956 tests; one Observer-pause timing test failed once in the full run and passed alone; two tests fixed in `2f0a166`). No application source changed since, so none was re-run.
- Protected `appsettings.Local.json` files and `D:\NiftySignal\backups` were unreadable from the development session; effective values there are unverified.
