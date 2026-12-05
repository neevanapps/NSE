# Standalone metrics: pre-registration of the experiment matrix

Written and committed **before any recorded session was run for this checkpoint**. Everything here is frozen; a later change creates a new, separately named experiment and the old one stays in the record. All 18 sessions are **Development** data. Nothing in this checkpoint can establish an edge; it can only decide which, if any, standalone metric deserves a bounded follow-up. Definitions of the metrics: `STANDALONE_METRICS_AUDIT.md`.

## 1. Question

Do individual dashboard metrics, taken one at a time, support rules for buying NIFTY weekly options that remain attractive after executable fills and costs? No composite, no combination of metrics, no tuning on pilot results.

## 2. The 32 variants (4 traded metrics × 4 reference forms × 2 interpretations)

Traded metrics: directional residual % (ATM±2), futures rolling strict ratio, relative CE–PE rolling strict ratio (notional), futures rolling return bps (benchmark). **Straddle residual % is not traded** (no direction); it is recorded per bar for the later outcome study.

Reference forms, for reading `x_t` of the metric at completed bar `t`:
1. **SinceOpen** `x_t − mean(valid readings since 09:30, excluding t)`.
2. **Prev10** `x_t − mean(previous 10 valid readings, excluding t)`.
3. **Prev15** the same with 15 (sensitivity).
4. **Zero** `x_t` itself against 0 (all four metrics have a meaningful zero: equal CE/PE residual; no net flow; no net price move).

Interpretation (`+` means the signed difference is positive):
- **Continuation**: `+` → buy **CE**, `−` → buy **PE**.
- **Reversal**: `+` → buy **PE**, `−` → buy **CE**.
Neither is assumed to be right; the sign of each metric is a hypothesis.

## 3. Exact rules (frozen)

- **Valid reading**: bar at/after 09:30 IST signal start, bar valid, metric finite. Invalid readings are skipped and never enter a history.
- **Warm-up**: SinceOpen, Prev10, Prev15 need at least 10 prior valid readings (Prev15: 15), so all reference forms start at the same bar unless they need more history; Zero has none. Before that the state is *Undefined*.
- **State**: `Positive` if `x_t − R_t > 0`, `Negative` if `< 0`, **`Neutral` on exact equality** (floating point `==`), `Undefined` when invalid or warming up. `R_t` is built from earlier readings only; `x_t` joins the history after its comparison. Averages are plain equal-weight per bar.
- **Crossing / signal**: the variant asks for an option side exactly while the state is Positive or Negative (mapped by the interpretation). Neutral and Undefined ask for nothing: they never open and **never exit** (missing data is not a signal).
- **Entry**: immediate entry, engine rules unchanged: window [09:30:00, 15:00:00) IST, readiness, ask inside ₹100–₹150 inclusive on a fresh executable quote (`MaxQuoteAge` 2 s placeholder), contract fixed for the opportunity (ranking: ask nearest the band midpoint, then smallest spread), 650 units validated against the date's lot size (65), marketable-limit order at the qualifying ask, execution on execution-time quotes with level-1 liquidity and the default latency. One position per variant; independent virtual books.
- **Exit**: when the state becomes the **strictly opposite** one (the signal now asks for the other option side), the whole position is sent through the engine's strategy-exit path; otherwise session liquidation. **SL, TP1 and final TP are disabled.** No daily-loss lockout, no trade cap.
- **Re-entry**: an episode is the maximal run of identical asked side. After an episode's attempt is consumed no second entry occurs inside it (engine rule *new episode required*). On an opposite crossing the opposite-side opportunity (capacity policy **Wait**, set for all research variants) waits for the slot to free and enters if everything still holds when it does; if the signal reverts first, the opportunity is cancelled (`StrategyInvalidated`).
- **Liquidation configuration recorded in every session result**: liquidation start **15:05 IST** is a TEST-ONLY harness value (decision D-14 unresolved); target flat by 15:10; unresolved positions at session end are reported, never closed in the books.
- **Costs**: provisional effective-dated schedule (STT 0.15 % of sell premium, exchange charge, SEBI, stamp duty, GST) plus **TEST-ONLY flat ₹20 per order** brokerage; gross, net, and net excluding the provisional components are all reported.
- No forced trade count; a variant with no trades reports zero trades and why (state counts, rejection reasons).

## 4. Session eligibility and the pilot

- **Eligible**: a session whose harness gates pass (opening coverage 15/15 minutes, freeze reconstructed, a ready bar exists). Sessions failing a gate are listed with the harness message as coverage exclusions; nothing else removes a session.
- **Pilots**, chosen before any outcome was viewed, from coverage facts only: **expiry** = 2026-09-22 (documented in CP5 as fully covered: 2.37 M rows, ready bar 09:31:11); **non-expiry** = the earliest-dated non-expiry session that passes the same gates (decided by the date list, not by any result). The coverage table of a pilot is read before its results.
- The pilots check the machinery (metrics CSV spot-checked by hand against the formulas, several trades traced from signal bar through contract selection, entry fill, exit order, exit fill, cost lines). Then the **unchanged** matrix runs on every eligible session, pilots included. Nothing is tuned on the pilots.

## 5. Required outputs (per variant and session, then aggregated)

Opportunities, entry attempts, filled trades, rejection and blocking reasons, closed/unresolved positions; gross, costs, net, net excluding provisional components; expectancy per closed trade, win rate, mean holding time; bid-based MFE/MAE (valid executable bids, per unit); max drawdown of the cumulative closed net in closing order; trades per session (median, min–max) and zero-trade sessions; expiry versus non-expiry; best session and best trade, and the net without each; Prev10 versus Prev15 pairs; signal-state counts and metric-availability counts per session.

## 6. How the result will be read (triage rules, written in advance)

These are **starting guesses for deciding whether a bounded follow-up is worth its cost, not significance tests**, and none of them validates anything:
- Consider a variant for follow-up only if **all** hold: at least 100 closed trades over the eligible sessions (so the expectancy has some resolution); net after all costs positive; net still positive without its best session and without its best trade; Prev10 and Prev15 siblings agree in sign; expiry and non-expiry sessions do not disagree in sign with a material trade count in both (otherwise reported as regime-specific).
- With 32 variants, a few will look positive by chance. A variant meeting the rules above is a *candidate for a sealed forward test design*, never a result. A flat or negative matrix is a legitimate and useful outcome and will be recorded as such.
- Daily trade counts are compared with the 5–15 per day band as information only; they are not tuned.

## 7. Not in scope

Metric combinations, thresholds or windows beyond 10/15, delayed-entry (A2) variants, SL/TP1/TP, the straddle outcome study, parameter sweeps, optimisation, any change to the engine, `Host`, `Dashboard`, database creation, migrations, deployment, orders.

## 8. Addendum before the first recorded run (rules above unchanged)

Added on request, before any recorded session was run; none of it alters a frozen rule.

- **Causal trace.** Every trade records the chain *signal bar available → opportunity created → entry intent (+ its quote's availability) → entry fill*, and every signal exit records *signal bar available → exit request (made after the unit that completed the bar) → order created → first attempt (after the configured latency) → fills (time, quote source id, price)*. Check: each link is not earlier than the previous, and every fill is strictly after the signal bar's availability and not before the first attempt. A failing chain is counted in the session notes and listed in the audit section of the report (the expected count is 0). A fill needs an executable bid/ask quote from the existing execution model; nothing is filled "within the same bar".
- **Re-centre audit (relative CE–PE rolling ratio).** For every entry into a Positive/Negative state the report records the band centre strike, the previous centre, whether the band was re-centred at that bar, the number of re-centres inside the 10-bar rolling window and among the reference readings, the number of distinct centres in the window, and a flag `AffectedByRecentre` (any of the three). Trades of the relative-ratio variants are split into affected and unaffected signals. The frozen rule (use the value as emitted, no reset) is not changed; the split only shows whether results depend on affected signals.
- **Straddle residual outcome study (descriptive, separate from the 32 variants, never traded).** For each reference form and each state of the straddle residual against it (Positive / Negative / Neutral / Any), at 15/30/60 minutes after the bar: mean absolute forward futures move (bps), mean forward futures range (bps), mean forward change of the straddle residual itself. Horizons that would end after 15:10 IST or beyond the data are unavailable, never shortened. Scopes `AllBars` and `Crossings` (entries into the state). No direction is invented and no significance is claimed; the unconditional `Any` row is the baseline.
- **Run order.** `scripts/research-run.ps1 -Stage Pilot` (session list, coverage gate for every date, pilot selection by the rule in section 4, pilot runs) then, after review and any documented defect fix with a pilot re-run, `-Stage Full` (the unchanged matrix on all other sessions that passed the gate).
