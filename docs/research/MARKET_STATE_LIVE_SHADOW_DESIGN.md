# Market State live shadow: technical design (proposal; nothing implemented)

Goal: a shadow-only Dashboard tab that shows the approved composite after each completed Fixed13650 bar, for observation and later shadow evaluation. No trading rule reads it; no Execution dependency; no change to any production calculator or formula.

## 1. Principles
1. **Same calculators.** Metric inputs come from the existing `NiftySignal.MarketSummary` calculators (`FuturesSummary`, `OptionSummary`/`DirectionSummary`, `DepthSummary`) fed by the same Observer rows the Dashboard already reads, for windows of 5, 10 and 20 bars. The Market State service never re-implements a metric. The calculators take `from..to` bar ranges (`DepthSummary.Fold`), but the Dashboard currently exposes specific windows and production parity was verified only for 5 and 10; the 20-bar window needs an explicit parity check before it is shown.
2. **Raw values.** Scores use the Metric `Raw`/`Num`/`Den` before any `MicroDevDisplay` inversion. Per metric the source field and unit are fixed by the artifact (`score_input`): ratio (`Num/Den x 100`) for Futures Price Dir, Enriched Dir, OFI5, Options Activity Dir and OFI5 Dir; `Raw` for Futures MicroDev5, Options Greek Delta Dir and Options MicroDev5 Dir.
3. **One calibration, fixed before the session.** The reference artifact (`calibration_reference_v1.json`, see report section 4) is the only calibration input.
4. **Causal.** Every value and every eligibility decision uses information available at that bar's close.

## 2. Data flow
```
Observer (bar close) -> adaptive_bar_publications (SessionId, BarSeq, Verified)   [existing, idempotent key]
        -> MarketStateService (hosted, background)  -> immutable snapshot (per session)  -> Dashboard tab (read-only)
                      \-> append-only shadow store (research/evaluation; optional)
```
- Trigger: a new `adaptive_bar_publications` row (or the Observer's in-process bar-complete notification) for the session. `Verified = false` bars are treated as unverified: windows containing them are unavailable with reason "bar not verified".
- Work runs off the UI thread in a hosted service reading through a bounded `Channel<BarCompleted>`; the tab only reads the latest immutable snapshot (pointer swap, push via the existing Dashboard refresh mechanism). A slow render or slow computation never blocks ingestion or the Observer.
- Per bar and window N in {5, 10, 20}: gather the N consecutive bars ending at `bar_seq`, run the calculators, extract the eight score inputs, apply `S = 100 tanh(1.09861228866811 x / ref)` with `ref = reference_for(artifact, metric, N, session DTE bucket)`.

## 3. Calibration identity
- Loaded once at service start and validated fail-closed (schema, body SHA-256, calibration sessions all in the authorized registry, positive references, pooling weights). Failure: the tab shows "calibration unavailable", no score is computed, nothing falls back to another reference.
- The session's DTE bucket (DTE0 / DTE1 / DTE2+ by calendar days to the weekly expiry, same rule as the mask) is fixed at session start from the instrument master. Pooled metrics use the pooled reference of that bucket; global metrics use the global reference.
- Every computed row carries `artifact_id`, `body_sha256`, `dte_bucket`. A restart with a different artifact starts a new line (never mixed in one series) and the tab states the version. New sessions are never added automatically; recalibration is a research action producing a new artifact id.

## 4. Causal eligibility (not the historical columns)
A window ending at bar `b` is valid only if all hold, each recorded as an explicit reason when not:
- **Receipt gap:** a live tracker of the designated futures token's `ReceivedAt` (inside 09:15 to 15:30 IST) flags a pause > 5 s. Any bar overlapping the gap (closed interval) is non-clean; a bar starting within 1 s after the gap ends is a catch-up bar and also non-clean. The gap is known when the next tick arrives, which is also when the bar that spans it closes, so the decision is causal.
- **After 15:30** bars are unassessed.
- **Zero-duration bar / multi-bar source event:** read from the bar's source-event metadata at close (`event_bars_closed`, duration); strict set = no multi-bar event in the window.
- **Constituent support:** per metric, the calculator's contract counts must equal the expected universe for the window (all required bars have events/rows: `allDepth`, `allMicro`, `allRows` rules); partial support makes that metric, and therefore the composite, unavailable.
- **Bar verification** flag (above) and a continuous sequence: any missing `bar_seq` inside the window makes it unavailable; windows are excluded whole, never bridged or renumbered.
- Retrospective items (the recorded audit exclusions) do not exist live and are not used.
Complete case: the composite needs all eight scores. If the four futures scores are valid and options are not, the standalone Futures score is displayed as a diagnostic and the composite, Options score, Pressure and agreement stay unavailable with the options reason shown.
Parity test target: replaying a recorded session through the live path must reproduce the research mask's decisions (integrity set, strict set) except for the declared retrospective differences.

## 5. Published values (per bar, per window)
`fut_score`, `opt_score` (standalone, available when their own four metrics are valid), `C` (composite = mean of the two), the eight `S_i` and weighted contributions `w_i S_i`, `Pressure = sum w|S|`, `MagnitudeAgreement = 100|C|/Pressure` (unavailable at zero pressure), `SignConsensus = 100|sum w sign(S)|`, `dte_bucket`, `artifact_id`, `valid`, `reasons[]`, bar timestamps (start, end, available), futures close. Labels must say that agreement figures are not probabilities.

## 6. Tab layout
Dedicated "Market State" tab: composite line chart for 5/10/20 bars on a fixed -100..+100 axis (no autoscale, zero line, gaps where invalid, never zero-filled); separate Futures and Options score lines; stacked or small-multiple normalized metric contributions; Pressure, MagnitudeAgreement and SignConsensus panel; NIFTY futures price aligned to the same real-time axis and bar sequence; a reasons panel listing the exact missing-data or contamination cause per window; "clean-window recovery" progress (consecutive clean bars since the last contamination out of N); footer with artifact version and DTE bucket. Display convention note: values are raw-sign scores; the existing MicroDev inversion is not applied here.

## 7. Robustness
- **Idempotence and duplicates:** computation is keyed by `(session_id, bar_seq, window, artifact_id)`; duplicate notifications and republished bars are no-ops unless the underlying bar row changed (then recompute that bar's windows once).
- **Ordering:** process strictly ascending `bar_seq` through a small reorder buffer; a gap in sequence marks windows unavailable (reason "missing bar k") and a late-arriving bar triggers recomputation of the affected windows only. Charts sort by `bar_seq`, not arrival time.
- **Restart recovery:** on start, load the artifact, read today's persisted bars, recompute from the first bar (or from the last persisted shadow row minus N) with the same calculators; rebuild the receipt-gap tracker from today's persisted futures tick `ReceivedAt` values (read-only, bounded). If receipts for the downtime cannot be reconstructed, the affected bars are marked "unassessed: service restart" and excluded conservatively. Mid-session artifact change is refused.
- **Failure isolation:** exceptions in the service are caught per bar, logged, shown as a reason, and never propagate to the Observer, Host or Execution. No new write path to production tables; the optional shadow store is a separate append-only table or file (owner decision), written asynchronously.
- **No execution dependency:** nothing under `NiftySignal.Execution*`, `Trading.*` or `PaperEngineV2*` references the service.

## 8. Verification plan (before any deployment)
1. Parity: recorded sessions replayed through the live path vs `composite_variants_long.csv` generated with the same per-session artifact semantics (tolerance 1e-9), for 5 and 10 bars first, then 20.
2. Causality: truncating the stream at any bar gives identical values for all earlier bars.
3. Duplicate, out-of-order and restart scenarios; artifact tamper and wrong-bucket refusals (the research validator's cases).
4. Render under load: bar processing stays within one bar interval and the UI thread is never blocked.
5. Source guard: a test that no trading project references the service.

## 9. Owner decisions needed first
(a) Accept raw MicroDev baseline and Activity Dir provisional status; (b) where the shadow rows persist (separate table or file); (c) whether 20-bar shows before its production parity check; (d) DTE bucket source for live (calendar DTE from the instrument master); (e) review of the TOB5 Options MicroDev5 form; (f) the calibration artifact itself, which uses only previously examined sessions.
