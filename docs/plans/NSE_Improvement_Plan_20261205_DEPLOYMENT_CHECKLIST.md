# Deployment checklist — everything after `d035940` (NOT executed)

Scope: the whole change on branch `feature/nse-improvement-plan-20261205` relative to the VM release `d035940` (24 commits): Phase A (Execution integrity gate, the `5f33b21` line), Composite Market State V1 (shadow only), calibration artifact v2, and the seven Improvement Plan items. **Nothing here was run.** No merge, push, deploy, VM change, live order or production database access was made. Deployment needs explicit owner approval and an approved window.

Facts below that are about the VM (strategy-file values, the installed startup script) come from the Phase A hand-over notes, not from the VM: **verify each against the VM before acting** (steps marked VERIFY).

## 0. Status of the earlier blockers and what remains for the owner

Verified release properties (from the repository at the tested revision) are marked **[R]**; configuration that must be checked on the VM is marked **[VM]**.

1. **Risk policy (decided by the owner, 2026-12-06): 20 trades and 10000 loss for every strategy.** **[R]** All eleven strategy files now carry it (2 lots, capital 50000 unchanged). **[VM]** Compare the VM's files with the release using the read-only commands and procedure in `NSE_Release_Strategy_Reconciliation_20261207.md`; do not copy the folder blindly.
2. **Startup script: corrected, manifest-driven.** **[R]** `scripts/deployment/Start-PaperSession.ps1` no longer hard-codes strategies, risk, hashes or release lists. It reads `release-manifest.json` (built from the release package by `New-ReleaseManifest.ps1`) whose SHA-256 is the single pin (`ReleaseManifestHash`; `UNSET` refuses to start). It validates exact enabled identities and versions, file hashes, quantity/capital/risk, AVG5 parent bindings, rejects any strategy file that is not in the release, checks the package hash list and every program file, requires a paper-only manifest, no order-routing assembly in the Execution folder and no live-routing setting, and compares the running service's loaded `id@version` list with the manifest. Safety checks that already existed (time zone, ledger flat, static IP, readiness, activation window) are unchanged. **The script and its tests could not be executed in the development session (PowerShell execution was blocked); they are NOT yet run.** Run `Test-ReleaseManifest.ps1` and `Test-PaperStart.ps1` (section 7) before relying on it. **[VM]** the installed script must be replaced by this one and the manifest hash pinned in it.
3. **Legacy NPT1 readers: retired, deferred.** **[R]** The legacy `trading` schema is not created; the retired NPT1-only toast and trade-event screenshot workflows stay unavailable when it is absent. Nothing active depends on it: the V2 positions and closed-trade grids read the pev2 ledger (`PaperEngineV2DataService`), V2 notifications come from the Execution alert outbox, and the scheduled Telegram Dashboard snapshots use the adaptive screenshot processor. The screenshot worker's trade-event candidate list is empty without the legacy ledger (tested); the legacy Paper Live page (NPT1) shows nothing. V2 trade-event-triggered toasts/screenshots were never implemented: **deferred functionality, no new subsystem was added.**
4. **No holiday calendar.** On a weekday exchange holiday the 09:25 task still starts the service; with no Observer session the protection policy blocks entries and flattens nothing (unit-tested), and the Observer "no session" alert fires.

## 1. What changes, by application

| Application | Changed? | Why |
|---|---|---|
| NiftySignalExecution | **yes (code, config, strategies)** | AVG5 parent binding and journal replay, Activity/s filter and its decision events, 7.1 diagnostics, futures-depth frame metrics, 10 strategy files, structured logging, `--export-avg5-pairs` read-only CLI |
| NiftySignalDashboard | **yes (code, config)** | Total rows, Depth Imb L5 (Inv), grids, Market State shadow service and page, AwaitingStart / start grace, screenshot retry/Failed, legacy-ledger probe, HTTPS rule, logging |
| NiftySignalHost | config only | Serilog text + JSON sinks, `Application` property |
| NiftySignalObserver | config only | the same logging change (no code path change; it already writes the Top-5 depth sidecar since migration `20261124060445`) |

Phase A prerequisites: the Execution integrity gate settings are in the Execution `appsettings.json` (`FuturesSilenceSeconds` 10, `OptionSilenceSeconds` 10, `BasketContractSilenceSeconds` 10, `CatchUpSettleSeconds` 2, `InterruptionProtectiveSeconds` 30). The Phase A mixed-release rules (Execution from the Phase A list, platform from the `d035940` list) no longer apply: this is a single new release; the startup script now validates this single release through the pinned release manifest (section 0.2); the old two-list mixed-release pins are gone.

## 2. Database and schema compatibility

- **EF migrations: none added** between `d035940` and this branch (185 migration files in both). The Top-5 futures depth sidecar (`adaptive_futures_depth5`, migration `20261124060445_AddFuturesDepth5Sidecar`) must already be applied on the VM database: VERIFY the Observer's migration history on the production database **read-only** by the owner, and that the Observer has been writing `adaptive_futures_depth5`.
- Host and Observer run `Database.Migrate()` at start; Execution and Dashboard do not. No schema is created by this release.
- Screenshot job enum gained `Failed = 5` (an existing integer column; no migration). Old rows are unaffected.
- The pev2 ledger tables are unchanged; the new ledger event kind `ActivityFilterPassed` is additive. **Old binaries cannot deserialize a ledger that contains it** and cannot parse `avg5Parent`: binaries, strategy folder and (after the first session) the ledger roll back together (section 9).
- The legacy `trading` schema is absent on a V2 deployment; the Dashboard now probes once, re-probes every 5 minutes, and never throws on SQLSTATE 42P01.
- Scratch-database evidence for all of the above is in the report; the production database was never touched.

## 3. Strategy folder and Shadow/Paper-only configuration

- Ten enabled strategies, one disabled (`TOTAL_VOTE_4_OF_6`), all 2 lots, capital 50000, 20 trades, 10000 loss **[R]**: `TOTAL_VOTE_5_OF_6` v4, `TOTAL_VOTE_5_OF_6_AVG5` v2, `PRICE_FLOW_DELTA_5_10_AVG5` v2, `TOTAL_ACTIVITY_5_10_AVG5` v2, `PRICE_FLOW_DELTA_5_10` v1, `TOTAL_ACTIVITY_5_10` v3, new `FUT_OPT_VOTE_7_OF_9`, `FUT_DEPTH_L5_5_10` and their `_AVG5` (v1). Five AVG5 files bind to their originals (`avg5Parent`); a missing parent fails only that strategy's activation (`MissingParent`).
- The Execution program has no broker or order-routing reference (asserted by a test); there is no live-order code path in this release. `Execution:Enabled` stays under `Set-PaperExecution.ps1` on the VM. Do not change either as part of this deployment.
- Preserve the VM's `appsettings.Local.json` (including `Execution:Enabled` and Telegram/connection settings); never overwrite it.
- Activity/s filter (`Execution:ActivityFilter`, shipped defaults **[R]**): Enabled true, `CurrentWindowBars` 5, `BaselineWindowBars` 100, `MinimumActivityPerSecond` 130, `MinimumRelativeActivityRatio` 0.70. The Host V2 runtime is disabled in production and does not apply the filter.
- **[VM]** Strategy files: follow `NSE_Release_Strategy_Reconciliation_20261207.md` (export, compare config hashes, decide, install file by file).

## 4. Market State V1 (Dashboard, shadow only)

- `MarketState:Enabled` is **false by default**. Enable it only for a session boundary (before 09:15 IST, restart the Dashboard, never mid-session) with `MarketState:Enabled=true` in the Dashboard `appsettings.Local.json`.
- `MarketState:ArtifactPath` defaults to `Calibration\market-state-calibration-17dev-v2.json` next to the Dashboard binaries. The file must be present and its SHA-256 must be `bfebf57337d7900ef1fb3c002935db01597f7162fb6432905bc1b2f84e87892e` (`Get-FileHash`); the 17 authorised calibration sessions are pinned in options; a mismatch makes the service refuse to start (the intended failure).
- `MarketState:JournalRoot` (default `D:\NiftySignal\research\MarketState`): must exist or be creatable by the Dashboard service account, with write permission and disk headroom; journals are append-only JSONL per day. Never point it at a historical research folder; existing research journals are not touched.
- Nothing in Execution reads Market State.

## 5. Scheduler (prepared, not applied)

`scripts/deployment/Set-ExecutionLaunchSchedule.ps1` (dry run by default; **not executed in the development session**, PowerShell execution was blocked, so its dry-run output is unverified: the owner runs it and reads the output before any apply).
- **Dry run (changes nothing):** `.\Set-ExecutionLaunchSchedule.ps1 -ComputerName <vm>` prints the time zone, the service start mode, any task that already launches `NiftySignalExecution`, any existing paper-start task, the planned change and the exact rollback command.
- **Existing launch mechanism:** the existing task `NiftySignal Paper Start` (08:00 Mon–Fri, runs `Start-PaperSession.ps1`) is complementary and is **not replaced**: it starts Dashboard/Host/Observer if stopped, waits for the login and activates paper Execution from 09:30. The 09:25 task only pre-starts the Execution service (so recovery, reconciliation and strategy load happen before 09:30); `Start-PaperSession.ps1` does not start the Execution service before activation, so the two do not start it twice. The script refuses to apply if another task already launches the service by name (no duplicate task) and registers its own task with `-Force` (re-applying replaces it, never duplicates it).
- **Apply (only with deployment approval):** add `-Apply` (machine must be India Standard Time; service to Manual start; task `NiftySignalExecution-Launch` Mon–Fri 09:25). **Rollback:** `Unregister-ScheduledTask -TaskName NiftySignalExecution-Launch -Confirm:$false; Set-Service NiftySignalExecution -StartupType <previous mode printed by the dry run>`.
- The Dashboard expects the start by 09:25 (`ExecutionHealth:ExpectedStartIst`) and alerts if it is still missing at 09:30 (`StartGraceSeconds` 300). Holidays and outside-session behaviour: section 0.4.

## 6. Logging, disk and HTTPS

- Every app now writes the plain-text log and `logs/structured/*.json`; each sink rolls daily and at 256 MiB, keeping 30 files: hard ceiling 30 × 256 MiB × 2 sinks per application (normal volume is far below; measured throughput is in the report). VERIFY free space on the log drive.
- The Telegram HTTP client logger is held at Warning so bot URLs/tokens never reach a log; EF command text is not logged.
- HTTPS redirection is enabled only when an HTTPS endpoint/port is configured; the VM serves HTTP only, so none is expected. Behind a TLS proxy set `HTTPS_PORT`.

## 7. Order of operations (outside market hours, owner-run)

1. VERIFY: services stopped or idle, ledger flat (`Start-PaperSession.ps1 -CheckFlat`), no open paper position; previous binaries, `appsettings.Local.json` and the strategy folder backed up (file copy with hashes).
2. On the build machine: package the release, run `New-ReleaseManifest.ps1` and `--list-strategies`; on the VM run the read-only export (reconciliation document) and reconcile. Run `Test-ReleaseManifest.ps1` and `Test-PaperStart.ps1` (below). Pin the manifest SHA-256 in `Start-PaperSession.ps1` and install it; run `Start-PaperSession.ps1 -CheckOnly` (read-only).
3. Stop NiftySignalExecution. Deploy Host, Observer, Dashboard binaries and config (keep `appsettings.Local.json`). Deploy Execution with the reconciled strategy folder.
4. Dashboard: confirm the calibration file hash; leave `MarketState:Enabled` false unless the owner enables it for the first full session.
5. Start in the usual order: Host/Observer, Dashboard, Execution last (or leave the 09:25 task to start it, section 5).
6. Enable nothing live. `Execution:Enabled` changes only through the existing `Set-PaperExecution.ps1` flow.

### Owner-run test commands for the startup script (ordinary PowerShell, not elevated; temporary folder only)

```powershell
powershell -NoProfile -File .\scripts\deployment\Test-ReleaseManifest.ps1
```

```powershell
powershell -NoProfile -File .\scripts\deployment\Test-PaperStart.ps1
```

Expected: `0 case(s) failed` and `0 scenario(s) failed`. `Test-ReleaseManifest.ps1` covers the valid ten-strategy release and deliberately invalid ones (unset/changed manifest, edited strategy file, extra or missing file, changed lots/risk/version/enabled, broken or non-enabled AVG5 parent, non-paper manifest, malformed commit, order-routing assembly, live-routing setting).

## 8. Smoke checks (first session)

- [ ] 09:16 Dashboard shows AWAITING START (not Silent) until 09:25; Execution reports by 09:30; a missed start shows MISSED START.
- [ ] Execution log: the intended strategies load ENABLED, no `MissingParent`, no faulted strategy; Activity/s filter status appears in decision/reject details and `ActivityFilterPassed` events appear on permitted entries (one per intent, never per tick).
- [ ] Every `Avg5ParentPaired` matches a parent trade; a parent exit produces a `ParentClosed` AVG5 exit. After the session run the read-only report: `NiftySignal.ExecutionService --export-avg5-pairs <fromUtc> <toUtc> <out.csv>` (reads the ledger, writes only the CSV).
- [ ] Futures Depth Imb L5 (Inv) is the negative of the stored `Imbalance` value; partial windows say "n/m partial" and publish no strategy value.
- [ ] Positions grids show Total rows; closed-grid Net equals the sum of rows; unavailable unrealized shows `unavailable`, never 0.
- [ ] The 09:30 Telegram screenshot renders all grids; no job in `Failed` (status 5); a Failed capture is never shown as delivered.
- [ ] No `42P01` errors; no HTTPS redirect warnings; `logs/structured/*.json` exists for all four apps.
- [ ] Any `ProtectionEpisode started/position/ended` lines: one start per episode, one line per position leaving the open set, one end. Review each.
- [ ] If `MarketState:Enabled`: `session.json` and `scores.jsonl` appear under the journal root; the page says SHADOW; a restart reuses the pinned artifact.

## 9. Rollback (complete)

1. Stop Execution (confirm flat first), then Dashboard, Host, Observer.
2. Restore the backed-up binaries, `appsettings*.json` and strategy folder from step 7.1 **together** (old binaries cannot parse `avg5Parent` or the `ActivityFilterPassed` event kind).
3. If the 09:25 task was applied: `Unregister-ScheduledTask -TaskName NiftySignalExecution-Launch -Confirm:$false; Set-Service NiftySignalExecution -StartupType <previous>`.
4. Restore the startup script and its pins if they were edited.
5. Market State: set `MarketState:Enabled=false`; leave the journal folder in place (it is evidence; never delete research journals or Phase A recovery artifacts).
6. If a session already ran on the new release, that day's pev2 ledger rows contain the new event kind: do not replay that day with the old binaries; keep the day's ledger for review (no historical record is deleted by rollback). No DB migration needs reverting (none was added).
7. Start in the usual order and run the previous release's smoke checks.

## 10. Recommended policy (not approved)

Five consecutive clean paper sessions before any live-readiness review. This validation proves behaviour on a scratch database, by fault injection and by component renders; it does not prove production reliability, which needs an actual shadow/paper session.
