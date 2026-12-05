# NSE Improvement Plan 2026-12-05 — consolidated implementation report

Branch `feature/nse-improvement-plan-20261205` (base `f0cfe5a`), local commits only: nothing merged, pushed or deployed. 59 files changed vs base.

## Requirement disposition
| Item | Status | Evidence |
|---|---|---|
| 1 Total rows | Done | `PaperGridTotals` + tfoot in both grids; sums only qty/P&L/charges; money total shows "unavailable" if any open position lacks a mark; tests (empty, multiple, partial, unavailable) |
| 2 AVG5 lifecycle | Done | `avg5Parent` binding, no entry timeout, one entry per parent, ParentClosed exit, same-contract evaluation; ImprovementPlanTests incl. replay determinism. Pair report = `Avg5ParentPaired` event + exit events only (no report tool) |
| 3 TOTAL_VOTE_5_OF_6 | Done (v4) | six ATM families, dual-window, MicroDev removed |
| 4 Depth Imb L5 (Inv) + widths | Done | `DepthImbDisplay` (display only), header/legend, zero stays +0; fixed table layout for the 4 grids. **Not verified visually** (no rendered screenshot taken) |
| 5 Four strategies | Done | FUT_OPT_VOTE_7_OF_9(+AVG5), FUT_DEPTH_L5_5_10(+AVG5); registry 294 |
| 6 Activity filter | Done | defaults 5/100/130/0.70, never blocks exits. No log line for *allowed* decisions |
| 7.1 ProtectionOutstanding | **Root cause not established** (no Dec 4 logs). Diagnostics added (`ProtectionEpisode` log). Hypothesis only: Dashboard counts any open position during a transient protective flatten. Alarm not weakened |
| 7.2 trading.runs | Fixed: legacy schema never migrated by V2; cached probe, no retry storm |
| 7.3 Screenshot jobs | Bounded attempts (8), exponential backoff, terminal `Failed`, manual recovery, 15 s grid wait and reason in error. Root cause of jobs 49/52 not proven (logs absent); race on async render is the hypothesis |
| 7.4 Top-5 gap | Not reproduced; hypothesis = depth sidecar persisted after bar row. Added explicit "not persisted yet" note; strategy frames refuse other-bar depth (Unknown, no vote) |
| 7.5 Logs | Text rolling logs already existed; added JSON structured logs + size cap for all four apps; test |
| 7.6 09:25 | Dashboard AwaitingStart + grace; missed start/left-over positions still alert; scheduler script prepared, **not applied** |
| 7.7 HTTPS | Redirect only when an HTTPS endpoint exists. Generic rate-limited duplicate diagnostics not added beyond existing `PollingFailureLogger` |

## Validation evidence
- Release builds: Host, Observer, ExecutionService, Dashboard — 0 errors.
- Full C# suite (Release): **3656 passed, 0 failed, 214 skipped** (3870 total).
- Skipped = env-gated tests (disposable Postgres `NSE_TRADING_TEST_DB`, benchmarks, recorded replay). The DB-backed tests were **not run**: a scratch Postgres on port 55433 was initialised and started, but creating the test database was denied by the permission layer; it was stopped again.
- Not done: Python tests, Composite regression beyond the C# suite, fault injection against a live DB, performance measurement, rendered dashboard screenshots, Dashboard/Runtime depth parity test, DB-backed `DbFrameInputSource.DepthAsync` test.
- No edge claims are made.

## Known gaps / caveats
CoverageMatrixTests flake did not recur. Host V2 runtime activity filter left Off (runtime disabled in production). See deployment checklist: `NSE_Improvement_Plan_20261205_DEPLOYMENT_CHECKLIST.md`.
