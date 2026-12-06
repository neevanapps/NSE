# NSE Improvement Plan 2026-12-05 — final validation and reliability closure report

Branch `feature/nse-improvement-plan-20261205` (base `f0cfe5a`; VM release `d035940`). Local commits only: nothing merged, pushed or deployed; no VM change; no production database access; no message sent to a real destination. All database evidence is from a disposable PostgreSQL 18 cluster on 127.0.0.1:55434 (stopped at the end).

## 1. Gap dispositions
| Item | Disposition | Evidence / limit |
|---|---|---|
| 1 Total rows | Done; rendered | positions dumps (totals, unavailable totals) viewed in the browser |
| 2 AVG5 lifecycle | Done; DB-backed | `Avg5ParentPostgresTests`: pending intent survives three restarts, no entry timeout over ten minutes, entry on a different contract than the original, one entry per parent, restart with the pair open, parent exit then restart before any exit fill, reversed put gets its own single pair, ledger replay equals stored ledger each restart. Read-only report `--export-avg5-pairs` (CSV: parent/contract identities, strikes, expiries, quantities, entry times/prices, delay, exits, net P&L, unmatched originals) |
| 3 Strategies / Activity decisions | Done | new `ActivityFilterPassed` event (once per intent) plus one `EntryRejected(ActivityFilter)` per blocked intent: bounded, structured, no per-tick log. **Host V2 runtime left as it was (disabled, filter not wired)**: wiring it broke three runtime tests whose frames carry no Activity data, so it was reverted; wire it before that runtime is ever enabled. Execution applies the guard. |
| 4 Depth Imb L5 (Inv) | Done; rendered | bullish/bearish/partial/short-session dumps. Long partial annotations wrap onto 3 lines in the narrow column (readable, not clipped) |
| 7.1 ProtectionOutstanding | **Root cause NOT established** | no Dec 3–4 logs/DB. Fault injection (missing then delayed quote; restart with exit outstanding) shows one start line, one line per position leaving the open set, one end line, single `ExitRequested`, single fill. Hypothesis only: transient protective flatten counted as outstanding |
| 7.2 legacy ledger | Done | real-PG test: absent schema probed once, re-probed after 5 min, mid-run 42P01 contained, other errors not swallowed. No V2 source exists for toasts / screenshot trade-event triggers: legacy readers stay NPT1-only (owner decision) |
| 7.3 screenshots | Done in code; root cause of jobs 49/52 **not established** (cannot be reconstructed); bounded retries, backoff, Failed, manual recovery, delayed grids, no starvation tested with a fake renderer; nothing sent anywhere |
| 7.4 depth availability | Done; real-PG | late sidecar: window Partial, never zero, no other-session/other-bar rows, recovers when the row arrives; empty session = no value. **Fix found by this work**: partial futures depth windows no longer publish a value to strategy frames. Dashboard/Execution map a row identically (test). Session 76 / bar 320 incident not reproducible from available evidence |
| 7.5 logging | Done | all four shipped configs: text + JSON, rotation, 30-file retention, 256 MiB cap, no HTTP-client URLs/tokens, no EF command text. 50,000 events through both sinks measured in the run (see test output) |
| 7.6 scheduler | Prepared; **dry run NOT executed** (not permitted from this session); apply/rollback documented |
| 7.7 HTTPS | Done (redirect only where an HTTPS endpoint exists) |

## 2. Test results (one consolidated final regression)
Command: `dotnet test NiftySignal.Tests -c Release` with `NSE_TRADING_TEST_DB` and `NSE_ADAPTIVE_MIGRATION_TEST_DB` pointing at the scratch cluster, `PGPASSFILE` set to a non-existent file, `NSE_MEMORY_BENCH=1`.
Result: 3,956 tests: **3,947 passed, 4 failed, 5 skipped** (214 skips before DB wiring).
- Failures and disposition: `RuntimeTests` ×2 and `BuildFailureRuntimeTests` ×1 were caused by my own Host V2 runtime Activity wiring (reverted; the three plus `ImprovementPlanTests` and the perf class re-run: 68 passed). `EvaluationPerformanceTests.ParseAndCompile_ThirtyStrategies_OneOffCost` failed on a single 871 ms outlier (p50 57 ms, p95 82 ms) under full-suite parallel load; it passed on isolated re-run. **The whole suite was not re-run after the revert** (single-line revert to base behaviour; targeted re-run only).
- Skips (5): recorded-data replay ×2 (`NSE_RECORDED_SOURCE/PRIORS`), `NSE_V2_REPLAY_SOURCE` replay, `NSE_INTEGRITY_BENCH_DIR` recorded benchmark, `MarketStatePerfDbTests` (needs `MARKET_STATE_PERF_OUT` and `pg_stat_statements`, not available on the scratch cluster). All require recorded production data or a server setting; none is a silent acceptance of a defect.
- Python: 72 `ResearchAnalysis` tests OK (`python -m unittest`; pytest absent). `tools/NiftyResearch/tests` is not importable as a unittest package and was not run.
- The DB-backed run found two real defects, both fixed: duplicate metrics in a test fixture (84 failures) and the partial-futures-depth hazard above.

## 3. Performance (scratch machine, indicative only)
Strategy evaluation per frame: 1/10/30 strategies p50 0.3/2.5/7.6 µs, p99 0.6/8.8/21.9 µs, 0 bytes allocated. Consumer `HandleAsync` with 10 strategies p50 13.8 µs, p99 33 µs. Frame construction p50 110 µs. Activity filter adds no allocation to those paths. Logging overhead and memory benchmark values are in the saved test output. No production-reliability claim is made.

## 4. Screenshots
Component-level HTML renders (not a full app or Playwright run) written by the render-dump tests to `docs/plans/screens_20261206/` and viewed in the built-in browser: positions totals, unavailable totals, Depth Imb L5 (Inv) bullish/bearish/partial/short-session, awaiting-start and missed-start banners, market summary. Not rendered visually: the four new strategies' rows and the pinned/Telegram layout beyond the existing render tests.

## 5. Open items and uncertainties
- Root causes unproven: 7.1 (Dec 4 incidents), 7.3 (jobs 49/52), 7.4 (session 76 / bar 320).
- Startup-script and strategy-risk-value conflicts (deployment checklist section 0) must be resolved by the owner before deployment.
- A restarted Execution with no recent ticks cancels a pending entry as stale (fail-safe, by design).
- No holiday calendar; no V2 source for toasts / trade-event screenshots.
- Deployment checklist: `NSE_Improvement_Plan_20261205_DEPLOYMENT_CHECKLIST.md`.

## 6. Monday 7 Dec Shadow/Paper readiness recommendation
**Not ready to deploy as-is; conditionally ready for Shadow/Paper once the owner resolves checklist section 0** (startup script rejects the new strategy set, risk values and hashes; strategy folder must be reconciled file by file). Code and scratch-DB evidence support running the Execution changes in paper mode with the four new strategies disabled for the first session, Market State left disabled unless enabled at a session boundary, and the 09:25 task not applied until the dry run has been reviewed. Production reliability is unproven until an actual shadow session.
