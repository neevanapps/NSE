# Deployment checklist — NSE Improvement Plan 2026-12-05 (NOT executed)

Nothing here has been run. No merge, push, deploy, VM change, live order or production DB access was made. Branch `feature/nse-improvement-plan-20261205` (base `f0cfe5a`). Deployment needs explicit approval and an approved window (`deploy.ps1` enforces its deployment-window guard).

## Apps to redeploy
| App | Why |
|---|---|
| NiftySignalExecution | Items 2, 3, 5, 6 (strategies, AVG5 lifecycle, activity filter, 10 strategy files), 7.1 diagnostics |
| NiftySignalDashboard | Items 1, 4, 7.2, 7.3, 7.4, 7.6, 7.7 |
| NiftySignalHost, NiftySignalObserver | 7.5 logging config only (appsettings); no code path change |

## Order
1. Outside market hours; back up binaries, `appsettings.Local.json`, strategy folder.
2. Stop NiftySignalExecution (deploy.ps1 does this), deploy Host/Observer/Dashboard, deploy Execution **with the new `paper-engine-v2-strategies/execution-service/` folder** (10 strategies; AVG5 files carry `avg5Parent`).
3. Start Execution last. Verify `Execution:Strategies` pins (artifact v2 pinning) — shipped versions: TOTAL_VOTE_5_OF_6 v4, TOTAL_VOTE_5_OF_6_AVG5 v2, PRICE_FLOW_DELTA_5_10_AVG5 / TOTAL_ACTIVITY_5_10_AVG5 +1 version, four new strategies v1 and v1_AVG5.

## Configuration
- `Execution:ActivityFilter` defaults already in appsettings: Enabled true, CurrentWindowBars 5, BaselineWindowBars 100, MinimumActivityPerSecond 130, MinimumRelativeActivityRatio 0.70.
- `ExecutionHealth:ExpectedStartIst` 09:25, `StartGraceSeconds` 300 (Dashboard appsettings; keep in `appsettings.Local.json` merge).
- Serilog: each app now also writes `logs/structured/*.json` (256 MB per file cap, 30 retained days). Check disk headroom.
- HTTPS redirection is enabled only if an HTTPS endpoint/port is configured; the VM serves `http://localhost:5210`, so none is expected. If TLS is terminated by a proxy, set `HTTPS_PORT`.
- Registry grew 286 -> 294 handles (append only); no DB migration. Screenshot job enum gained `Failed = 5` (int column; no migration).

## Scheduler (prepared, not applied)
`scripts/deployment/Set-ExecutionLaunchSchedule.ps1` (dry run by default). Verifies VM timezone is India Standard Time, sets service StartMode Manual and a Mon–Fri 09:25 task. Apply only with deployment approval.

## Rollback
Redeploy previous binaries and previous strategy folder (the old AVG5 files are standalone; the new parser keys `avg5Parent` are unknown to old binaries, so binaries and strategy folder must roll back together). Restore Dashboard `appsettings`. Historical trade records are untouched by this change.

## Monday checklist (first session after deployment)
- [ ] 09:16 Dashboard shows AWAITING START (not Silent); Execution reports by 09:25–09:30.
- [ ] Execution log: 10 strategies activated, no `MissingParent`; Activity filter status visible in rejected-entry details.
- [ ] Futures Depth Imb L5 (Inv) sign opposite to the raw stored value in `adaptive_futures_depth5`.
- [ ] Positions grids show Total rows; closed-grid Net equals the sum of rows.
- [ ] First 09:30 Telegram screenshot renders all four summary grids; no job in Failed (`Status=5`).
- [ ] No `42P01` (trading.runs) errors; no per-request HTTPS redirect warnings.
- [ ] `logs/structured/*.json` present for all four apps.
- [ ] Any `ProtectionEpisode` lines in the Execution log are reviewed (new 7.1 diagnostics).
- [ ] Parent/AVG5 pairing: every `Avg5ParentPaired` event matches a parent trade; a parent exit produces a `ParentClosed` AVG5 exit.
- Recommended policy (not yet approved): five consecutive clean paper sessions before any live-readiness review.
