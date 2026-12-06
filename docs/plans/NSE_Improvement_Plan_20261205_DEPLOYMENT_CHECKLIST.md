# Deployment checklist — everything after `d035940` (NOT executed)

Scope: the whole change on branch `feature/nse-improvement-plan-20261205` relative to the VM release `d035940` (24 commits): Phase A (Execution integrity gate, the `5f33b21` line), Composite Market State V1 (shadow only), calibration artifact v2, and the seven Improvement Plan items. **Nothing here was run.** No merge, push, deploy, VM change, live order or production database access was made. Deployment needs explicit owner approval and an approved window.

Facts below that are about the VM (strategy-file values, the installed startup script) come from the Phase A hand-over notes, not from the VM: **verify each against the VM before acting** (steps marked VERIFY).

## 0. Decisions the owner must make first (blockers)

1. **The startup script rejects this release as it stands.** `Start-PaperSession.ps1` (installed and the Phase A proposal) hard-codes: exactly six enabled strategies (`PRICE_FLOW_DELTA_5_10`, `_AVG5`, `TOTAL_ACTIVITY_5_10`, `_AVG5`, `TOTAL_VOTE_5_OF_6`, `_AVG5`), capital 50000, lots 2, `maxDailyTrades` 20, `maxDailyLoss` 10000 for every enabled strategy, SHA-256 pins for the two PFD files, and approved-release hash lists (platform `d035940`, Execution `5f33b21`). This release (a) enables four more strategies (`FUT_OPT_VOTE_7_OF_9`, `FUT_DEPTH_L5_5_10` and their `_AVG5`), whose shipped risk is `maxDailyTrades` 5 / `maxDailyLoss` 1500, (b) changes `PRICE_FLOW_DELTA_5_10_AVG5.json` (v2, so its pin fails), and (c) changes every binary. The script would refuse to activate. Decide: either extend the script's expected list, risk values, hashes and release lists (an owner-approved edit, then re-run its rehearsal suite), or ship the four new strategies with `"enabled": false` for the first session.
2. **Do not copy the repository strategy folder over the VM's.** The repository ships `TOTAL_*` with `maxDailyTrades` 5 / `maxDailyLoss` 1500; the script expects 20 / 10000, so the VM's files carry owner overrides (VERIFY). Replace files individually and re-apply the VM's risk values, or compare the VM folder with the repository file by file first.
3. **Legacy readers.** There is no Paper Engine V2 source for the toast / screenshot-trade-event triggers, so those readers stay NPT1-only (nothing is lost on a V2 deployment). Confirm that is acceptable.
4. **No holiday calendar.** On a weekday exchange holiday the 09:25 task still starts the service; it finds no Observer session, blocks entries and holds nothing; the existing "no session" alert fires.

## 1. What changes, by application

| Application | Changed? | Why |
|---|---|---|
| NiftySignalExecution | **yes (code, config, strategies)** | AVG5 parent binding and journal replay, Activity/s filter and its decision events, 7.1 diagnostics, futures-depth frame metrics, 10 strategy files, structured logging, `--export-avg5-pairs` read-only CLI |
| NiftySignalDashboard | **yes (code, config)** | Total rows, Depth Imb L5 (Inv), grids, Market State shadow service and page, AwaitingStart / start grace, screenshot retry/Failed, legacy-ledger probe, HTTPS rule, logging |
| NiftySignalHost | config only | Serilog text + JSON sinks, `Application` property |
| NiftySignalObserver | config only | the same logging change (no code path change; it already writes the Top-5 depth sidecar since migration `20261124060445`) |

Phase A prerequisites: the Execution integrity gate settings are in the Execution `appsettings.json` (`FuturesSilenceSeconds` 10, `OptionSilenceSeconds` 10, `BasketContractSilenceSeconds` 10, `CatchUpSettleSeconds` 2, `InterruptionProtectiveSeconds` 30). The Phase A mixed-release rules (Execution from the Phase A list, platform from the `d035940` list) no longer apply: this is a single new release; the startup script's release lists must be regenerated for it (section 0.1).

## 2. Database and schema compatibility

- **EF migrations: none added** between `d035940` and this branch (185 migration files in both). The Top-5 futures depth sidecar (`adaptive_futures_depth5`, migration `20261124060445_AddFuturesDepth5Sidecar`) must already be applied on the VM database: VERIFY the Observer's migration history on the production database **read-only** by the owner, and that the Observer has been writing `adaptive_futures_depth5`.
- Host and Observer run `Database.Migrate()` at start; Execution and Dashboard do not. No schema is created by this release.
- Screenshot job enum gained `Failed = 5` (an existing integer column; no migration). Old rows are unaffected.
- The pev2 ledger tables are unchanged; the new ledger event kind `ActivityFilterPassed` is additive. **Old binaries cannot deserialize a ledger that contains it** and cannot parse `avg5Parent`: binaries, strategy folder and (after the first session) the ledger roll back together (section 9).
- The legacy `trading` schema is absent on a V2 deployment; the Dashboard now probes once, re-probes every 5 minutes, and never throws on SQLSTATE 42P01.
- Scratch-database evidence for all of the above is in the report; the production database was never touched.

## 3. Strategy folder and Shadow/Paper-only configuration

- New/changed strategy files (shipped versions): `TOTAL_VOTE_5_OF_6` v4, `TOTAL_VOTE_5_OF_6_AVG5` v2, `PRICE_FLOW_DELTA_5_10_AVG5` v2, `TOTAL_ACTIVITY_5_10_AVG5` v2, new `FUT_OPT_VOTE_7_OF_9` v1, `FUT_DEPTH_L5_5_10` v1 and their `_AVG5` v1. All AVG5 files carry `avg5Parent`; a missing parent fails the strategy's activation with `MissingParent` (nothing else is affected).
- Every strategy is paper: no live-order path exists in the shipped Execution configuration; `Execution:Enabled` stays under `Set-PaperExecution.ps1` on the VM. Do not change that script or the setting as part of this deployment.
- Preserve the VM's `appsettings.Local.json` (including `Execution:Enabled`, `Execution:Strategies` pins and any risk overrides); do not overwrite it.
- Activity/s filter (`Execution:ActivityFilter` in the shipped `appsettings.json`): Enabled true, `CurrentWindowBars` 5, `BaselineWindowBars` 100, `MinimumActivityPerSecond` 130, `MinimumRelativeActivityRatio` 0.70. Disabling is `Enabled=false` in `appsettings.Local.json`.

## 4. Market State V1 (Dashboard, shadow only)

- `MarketState:Enabled` is **false by default**. Enable it only for a session boundary (before 09:15 IST, restart the Dashboard, never mid-session) with `MarketState:Enabled=true` in the Dashboard `appsettings.Local.json`.
- `MarketState:ArtifactPath` defaults to `Calibration\market-state-calibration-17dev-v2.json` next to the Dashboard binaries. The file must be present and its SHA-256 must be `bfebf57337d7900ef1fb3c002935db01597f7162fb6432905bc1b2f84e87892e` (`Get-FileHash`); the 17 authorised calibration sessions are pinned in options; a mismatch makes the service refuse to start (the intended failure).
- `MarketState:JournalRoot` (default `D:\NiftySignal\research\MarketState`): must exist or be creatable by the Dashboard service account, with write permission and disk headroom; journals are append-only JSONL per day. Never point it at a historical research folder; existing research journals are not touched.
- Nothing in Execution reads Market State.

## 5. Scheduler (prepared, not applied)

`scripts/deployment/Set-ExecutionLaunchSchedule.ps1` is a dry run by default and was **not executed** in this validation (the run was not permitted from the development session). Dry run (changes nothing): `.\Set-ExecutionLaunchSchedule.ps1 -ComputerName <vm>` prints the time zone, the service start mode, any other task that already launches the service and the exact rollback command. It refuses to apply unless the machine is on India Standard Time, the service exists and no other task launches it. Apply (only with deployment approval): add `-Apply` (service to Manual start, task `NiftySignalExecution-Launch` Mon–Fri 09:25). Rollback: `Unregister-ScheduledTask -TaskName NiftySignalExecution-Launch -Confirm:$false; Set-Service NiftySignalExecution -StartupType <previous mode printed by the dry run>`. The Dashboard expects the start by 09:25 (`ExecutionHealth:ExpectedStartIst`) and alerts if it is still missing at 09:30 (`StartGraceSeconds` 300). `Start-PaperSession.ps1` also starts services: run the dry run first and resolve any duplicate launcher before applying.

## 6. Logging, disk and HTTPS

- Every app now writes the plain-text log and `logs/structured/*.json`; each sink rolls daily and at 256 MiB, keeping 30 files: hard ceiling 30 × 256 MiB × 2 sinks per application (normal volume is far below; measured throughput is in the report). VERIFY free space on the log drive.
- The Telegram HTTP client logger is held at Warning so bot URLs/tokens never reach a log; EF command text is not logged.
- HTTPS redirection is enabled only when an HTTPS endpoint/port is configured; the VM serves HTTP only, so none is expected. Behind a TLS proxy set `HTTPS_PORT`.

## 7. Order of operations (outside market hours, owner-run)

1. VERIFY: services stopped or idle, ledger flat (`Start-PaperSession.ps1 -CheckFlat`), no open paper position; previous binaries, `appsettings.Local.json` and the strategy folder backed up (file copy with hashes).
2. Resolve section 0 (startup script, strategy risk values). Re-run the startup script's rehearsal suite on a copy.
3. Stop NiftySignalExecution. Deploy Host, Observer, Dashboard binaries and config (keep `appsettings.Local.json`). Deploy Execution with the reconciled strategy folder.
4. Dashboard: confirm the calibration file hash; leave `MarketState:Enabled` false unless the owner enables it for the first full session.
5. Start in the usual order: Host/Observer, Dashboard, Execution last (or leave the 09:25 task to start it, section 5).
6. Enable nothing live. `Execution:Enabled` changes only through the existing `Set-PaperExecution.ps1` flow.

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
