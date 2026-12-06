# NSE release preparation report (Monday 7 December 2026 Shadow/Paper)

> **Correction 2026-12-06:** production is the owner's Windows desktop (`D:\NiftySignal`), not a VM. Every deployment instruction in this report is superseded by `NSE_Improvement_Plan_20261205_DEPLOYMENT_CHECKLIST.md` (desktop procedure). `Set-ExecutionLaunchSchedule.ps1` was removed; the existing `NiftySignal Paper Start` task remains the only launcher and no 09:25 scheduler is created (checklist section 7). The pin in `Start-PaperSession.ps1` and the manifest sit outside the hashed package, so there is no circular hash.

Branch `feature/nse-improvement-plan-20261205`; baseline `d035940` (deployed), `f0cfe5a` (integration), closure `e06914e`. Local commits only: nothing merged, pushed or deployed; production untouched; no live orders; no production database touched.

## Changes since the closure
- Owner decision applied: all eleven strategy files carry `maxDailyTrades` 20 / `maxDailyLoss` 10000 (2 lots, capital 50000 unchanged; no version bump).
- `scripts/deployment/Start-PaperSession.ps1`: manifest-driven (details in the checklist section 0.2); `New-ReleaseManifest.ps1`, `Test-ReleaseManifest.ps1`, `Test-PaperStart.ps1`, `Set-PaperExecution.ps1` copied into the repository; `Set-ExecutionLaunchSchedule.ps1` now reports the existing paper-start task. **None of the PowerShell scripts could be executed in the development session (execution blocked); they are unrun.**
- Read-only CLI `NiftySignal.ExecutionService --list-strategies` (identity, version, enabled, config hash, quantity, capital, risk, AVG5 parent).
- Docs: `NSE_Release_Strategy_Reconciliation_20261207.md` (per-strategy comparison, read-only desktop commands, procedure), updated deployment checklist.

## Final regression
Tested revision `466c7cb` (full run, scratch PostgreSQL 18 on 127.0.0.1:55434, `PGPASSFILE` pointing at a non-existent file): **3,956 tests: 3,948 passed, 3 failed, 5 skipped.**
- Two failures were tests that still asserted the old 5 / 1500 risk (`ImprovementPlanTests`, `ExecutionServiceStrategyTests`): assertions updated to the owner-approved 20 / 10000 (test-only commit after the run); the two classes pass (49 tests in the targeted run).
- One failure, `AdaptiveObserverPausePostgresTests.FailingCacheReads_AndSlowFinalizationReads...` (a 2.6 s heartbeat gap against a timing bound, under full-suite parallel load): passed in the isolated run; a load-sensitive timing test, not a release-code change (nothing in the Observer changed). It was run once alone, not repeated.
- Skips (5): recorded-data replay (`NSE_RECORDED_SOURCE`/`PRIORS`, ×2), Host replay (`NSE_V2_REPLAY_SOURCE`), recorded benchmark (`NSE_INTEGRITY_BENCH_DIR`), Market State DB perf (`MARKET_STATE_PERF_OUT` + `pg_stat_statements`). All need recorded production data or a server setting.
- Performance: 30-strategy compile p50 74 ms, p99 130 ms in this run (the earlier 871 ms outlier did not recur). No other outlier flagged.
- The whole suite was not re-run after the test-assertion fix (targeted classes only).
- Python: the 72 `ResearchAnalysis` tests passed earlier and were not repeated. `tools/NiftyResearch/tests` cannot be run with `unittest discover` (the folder is not an importable package, and pytest is not installed); no refactoring was done, it does not block any mandatory test.

## Focused release checks
- **Legacy readers:** active V2 position monitoring, the V2 ledger, V2 notifications and scheduled Telegram snapshots do not use `trading.runs`; only the retired NPT1 toast/trade-event workflows are inactive without it. V2 trade-event toasts/screenshots were never built: deferred.
- **Ten-strategy registration:** `--list-strategies` on the built Execution lists 11 files, 10 enabled; positions-grid renders include the four new strategies.
- **Telegram capture layout:** the summary renders (full and partial-depth) were loaded at the capture renderer's 1920×1080 viewport: both tables fit with zero horizontal overflow (17 and 16 columns). Controlled component render, not a Playwright run.
- **Structured logging:** the shipped configs of all four apps are tested (text + JSON, rotation, 30-file retention, 256 MiB cap, no HTTP-client URLs/tokens); disk ceiling 30 × 256 MiB × 2 sinks per app.
- **No live order routing:** no broker reference or order-placement code in the Execution projects (test-asserted); the startup script now also checks it on the VM.
- **Scheduler:** dry run and rollback are documented but **not executed** (blocked); the duplicate-task safeguard and the coexistence with the existing `NiftySignal Paper Start` task are by code review only. Holiday / no-session behaviour is covered by the protection-policy and Observer-health unit tests.

## Owner decisions / actions required
1. Run `Test-ReleaseManifest.ps1` and `Test-PaperStart.ps1`, and the scheduler dry run, on a machine where PowerShell may run; send me any failure.
2. Run the read-only desktop export and reconcile per the reconciliation document; decide any same-version config-hash difference (accept or bump version).
3. Package the release, generate the manifest, pin its hash, install the startup script.
4. Confirm the first-session approach for Market State (disabled unless enabled at a session boundary) and the 09:25 task (apply only after the dry-run review).

## Remaining limitations
Historical causes unproven (4 Dec ProtectionOutstanding, screenshot jobs 49/52, session 76 / bar 320). No holiday calendar. No production-reliability claim before an actual shadow/paper session. VM state (strategy values, installed scripts, tasks) is unverified.

## Readiness recommendation
**Conditionally ready for Monday Shadow/Paper**, with the ten-strategy configuration, provided the owner completes the four actions above, in particular running the PowerShell tests (the startup script is the single component whose behaviour I could not execute) and the VM strategy reconciliation. If the startup-script tests or the reconciliation show a problem, do not deploy; run paper without the automated start script only with owner approval. Deployment and rollback procedure: `NSE_Improvement_Plan_20261205_DEPLOYMENT_CHECKLIST.md` sections 7 and 9.
