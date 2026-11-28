# Weekend acceptance: Phase A audit and Phase B record (2026-11-28)

Branch `feature/weekend-replay-acceptance` from `b8f5f70`. Nothing committed, merged, pushed or deployed. `master` is the rollback baseline.
Mandate: [NSE_WEEKEND_REPLAY_ACCEPTANCE_MANDATE.md](NSE_WEEKEND_REPLAY_ACCEPTANCE_MANDATE.md).

## 1. Decisions needed from the owner

### 1.1 Replay approval gate

A full replay (recorded ticks → production Host ingestion → Observer → Execution → Dashboard, historical dates unchanged) is **not possible without production changes**:

| Obstacle | Where |
|---|---|
| Host constructs the broker tick source directly | `NiftySignal.Host/MarketDataIngestionWorker.cs` (`new FlatTradeTickSource`) |
| Host needs a live broker session and resolves instruments from the broker | same file (`session.IsValidAt(UtcNow)`, `ResolveInstrumentsAsync`) |
| Host runs only on weekdays inside market hours, by the system clock | same file |
| Observer chooses its trading day and window from the system clock | `ObserverRuntime/AdaptiveObserverWorker.cs` `ExecuteAsync` |
| Dashboard and recovery services read the system clock directly | Dashboard, ObserverRuntime |
| The existing backtest tick source orders by exchange time, not recorded arrival order | `Backtest/BacktestTickSource.cs` |

The Execution service already takes an injected `TimeProvider`.

Lines that read the system clock (text search; not every one needs changing): Dashboard 52, Host 32, ObserverRuntime 29, Ingestion 4, ExecutionService 2, PaperEngineV2.Runtime 1.

| Option | What changes | What is replayed | Limits |
|---|---|---|---|
| **A. Full** | Live-path clock reads use an injected `TimeProvider`; Host gets an injectable tick source, instrument source and session check; a replay-only clock that refuses to start unless every database is loopback and named `replay_*` | Host, Observer, Execution, Dashboard | Changes ingestion and clock code two days before paper trading; ingestion certification must be repeated. Speeds above 1x additionally need all poll and timeout delays on the same clock, otherwise freshness limits are distorted. A 1x day takes about 6 h 15 min |
| **B. Reduced, code change** | Clock seam in Observer and Dashboard only; a separate feeder writes recorded ticks to a scratch trading database and pushes to the Dashboard | Observer, Execution, Dashboard | Host ingestion not exercised; production clock code still changes |
| **C. Reduced, no production change** | The same feeder, run on a disposable Windows VM or Sandbox whose system clock is set to the recorded day | Observer, Execution, Dashboard, unchanged binaries | Host ingestion not exercised; 1x only; needs owner-assisted environment setup. **Not yet verified** that the clock can be held there |

Not acceptable: shifting historical dates, changing this desktop's clock, disabling freshness protection.

**Recommendation:** C before Monday, reported as a reduced-scope replay; A afterwards. It leaves the code that will trade on Monday as it is. If C's environment cannot be set up, choose between A at 1x and no replay before Monday.

**Superseded later on 2026-11-28:** the owner approved a reduced-scope replay. No VM or Sandbox is needed for the Observer and Execution (they accept a simulated clock); the owner then approved a Dashboard replay mode (§2.6). See [NSE_WEEKEND_REPLAY_RUNBOOK.md](NSE_WEEKEND_REPLAY_RUNBOOK.md).

### 1.2 Depth L5 coverage policy

A zero-duration bar (a bar split from the same market update) receives no depth events by construction, because the boundary is `(start, end]`. Every window containing such a bar therefore has no Depth L5 and no MicroDev5 for **any** option contract. How often this happens on real data is **not yet measured**; it may be a major cause of empty cells. No policy was changed. **Recommendation:** measure on 23 November first; change nothing before that.

## 2. Phase B changes

### 2.1 Greeks

IV, Delta and Vega "Chg% Dir" are now the mean per-contract percentage change per side, CE minus PE, in percentage points ([MARKET_SUMMARY_METRICS.md](MARKET_SUMMARY_METRICS.md) §2.1). No shipped strategy reads these metrics. Frame values stored before this change are not comparable. The option context grid is unchanged. Numerical behaviour for small denominators on real data is **not yet assessed**.

### 2.2 Depth diagnostics

Each unavailable Depth L5 / OFI5 / MicroDev5 cell now carries a cause (not stored, withheld, inconsistent, invalid books, feed gap, no five levels, unchanged only, no message, no eligible contract, no transition), shown in the tooltip with the excluded contracts, and logged by the Dashboard when it appears, materially changes or recovers. No value or coverage rule changed.

### 2.3 Logging

**Defect fixed:** a failing opportunity-log insert escaped after the ledger commit. The cycle failed, the engine was rebuilt, and that input's ledger event lines and its direct liquidation / strategy-fault alerts were skipped. The insert is now contained per row and logged.

| Area | Now logged |
|---|---|
| Trade decisions (Execution) | `TradeDecision` per completed bar and strategy (values, conditions, candidates, quotes, limits, Avg5, position, lag); `TradeNotEvaluated` with reason; `TradeOutcome`; `TradeWaiting` on change and end with duration. Written only after commit; replayed inputs are not repeated |
| Repeating failures | First three, then every 60th, then recovery with count and duration |
| Execution service | Strategy fault stack, classification failures, frame assembly and VIX read failures, replay and reconciliation failures, ownership loss, uncertain Telegram delivery |
| File logs | All four services also write `logs/niftysignal*-startup-.log` for failures before configuration. The Dashboard previously had **no file logging**; it now writes `logs/niftysignal-dashboard-.log` (30 days) |
| Dashboard | Previously silent refresh and read failures now logged |

Handlers left silent, judged acceptable: missing-table schema fallbacks; sidecar cleanup after an already logged error; browser disconnects; Telegram senders that return an outcome to the caller; screenshot processor (exception type only, to protect the token); execution store unlock; `Trading.Recovery`; Dashboard V2 configuration JSON parse.

**Open findings, not changed:**

1. The Host's top-level fatal handler does not set a non-zero exit code (Observer and Execution do), so Windows service recovery may not restart it.
2. A hosted service that throws stops its host with exit code 0 by default.
3. Failure counters in the in-Host V2 runtime / handoff and in paper-engine mark and sink paths are counted but not logged. Whether the in-Host runtime is enabled in the deployed configuration was not verified.

### 2.4 Test result

Full `NiftySignal.Tests` run, Release, 2026-11-28, after the Phase B changes: **3146 passed, 0 failed, 170 skipped** (3316 total). A first run had one failure: the logging change had given the Dashboard toast component a general service provider, which `Toasts_CannotReachAnyTradingOrNotificationWritePath` forbids. The component was changed to report through the read-only ledger service it already had; the test was not changed.

### 2.5 Daily diagnostic bundle

`scripts/collect-daily-diagnostics.ps1` copies the day's log files and writes `report.md` (log levels, grouped exceptions, recovery lines, processing lag, decisions per strategy, entry blocks, depth episodes) and, when database names are given, persisted ticks, data gaps, bar publication, observer runtime, opportunities, ledger events, results, positions and a log-against-database reconciliation. It reads only; database sessions are forced read-only; no password is a parameter.

**Status: partly run.** The owner ran it once with Host, Execution and Dashboard logs missing; it reported that correctly. Complete logs, database summaries, reconciliation and Windows PowerShell 5.1 are not yet validated. Its log patterns were checked against sample lines built from the message templates. Not covered: ticks before persistence, IV / Delta / Vega coverage, calculation discrepancies, time blocked between bars, heartbeat history.

```powershell
.\scripts\collect-daily-diagnostics.ps1 -TradeDate 2026-11-30 -LogRoot <folder containing the services' logs>
```

### 2.6 Dashboard replay mode

Owner-approved, off by default (`Replay:Enabled`). New: `DashboardClock`, `ReplayMode` (startup guard, clock reader, broker block), `ReplayBanner`, a session selector in the observer panel. Changed to read the dashboard clock: observer data service, live quote service, status bar, quote panel, observer panel, paper positions panel, health monitors. No strategy, metric or execution code changed. Scope and limits: run book. Tests: `ReplayModeTests` (19). Full run after this change: **3165 passed, 0 failed, 170 skipped** (3335). Not yet started against a replay.

## 3. Not yet done

Replay (Phase C), recovery tests (Phase D), the rest of the diagnostic script validation, the Greek numerical check and depth impact measurement (tool stage `replay-analyze` built, not run), packages, certification and GO/NO-GO. Certifications made on the earlier source tree do not cover the changed code. PostgreSQL-backed tests are skipped in this session (no test database is configured).
