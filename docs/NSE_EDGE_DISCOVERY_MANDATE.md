# NSE — Edge Discovery & Option-Buying Research Mandate

**Document ID:** `NSE-EDGE-MANDATE/3`  
**Date:** 2026-11-24  
**Proposed repository location:** `docs/NSE_EDGE_DISCOVERY_MANDATE.md`  
**Applies to:** Claude/AI edge-discovery tasks, human research, historical backtests, replay, strategy design, paper-trading promotion reviews.  
**Status:** Adopted by the owner on 2026-11-24 for documentation and research-agent setup (uncommitted local change until the owner commits it). It does **not** modify running code, strategy JSON, risk settings, or VM configuration. §16 was added at adoption from the verified 2026-11 dataset audit.  
**Repository evidence reviewed:** `neevanapps/NSE`, `master` (originally observed SHA `b8485ff5e3739dea53b257e838dbc39fe9e1f27b`; re-verified at adoption on local HEAD `459f8b4e418e5df5b4ffbed9ff6c4e507db00347`, where the files cited in §10 are unchanged since the original SHA). Revalidate current source before execution.

> **Mission:** Discover a reproducible, executable, *long-option* edge in NIFTY using the existing fixed-volume **13,650-unit futures-bar** clock and available futures/option market-microstructure data. Prefer **0–5 naturally justified new trades per trading day** and seek approximately **80% of the regular trading session in a position** *only to the extent that verified edge, executable prices, and acceptable risk support it*. Never invent entries, force holding time, or optimize against sealed validation data to satisfy these preferences.

---

## 1. Authority, scope, and rule priority

1. **This document is the consolidated trading/research objective.** It supersedes only conflicting *high-level aspirational statements* (for example, the older "5–10 trades/day" goal in `CLAUDE.md` and `AGENTS.md`) once adopted by the owner. It does **not** silently override any active executable configuration, previously frozen experiment, safety gate, cost model, or production policy.
2. **All 15 rules** in `docs/BACKTEST_RULES.md` are retained in §5. Its explicit historical-experiment exceptions remain documented. The executable premium-selection default in Rule 8 is **not** removed.
3. **Safety and data correctness outrank objectives:** no look-ahead, causal availability, verified bars, contract continuity, fail-closed entries, daily risk protection, and no unauthorized real orders outrank trade count, hold time, profit targets, and any agent-generated recommendation.
4. **Single source for actual behavior is code + frozen session/config evidence**, not stale design documents or previous chat summaries. Cite paths, versions, and exact settings in research reports.
5. **No unilateral mutations:** The agent may inspect code, propose hypotheses, and run authorized read-only/isolated research. It must not change source, strategy JSON, migrations, deployed VM, production databases, broker routes, or release branches, and must not commit/merge/push/deploy without explicit owner approval. Creating new persisted datasets also needs prior approval as required by existing project instructions.
6. **Separate research from execution:** AI determines *what to test*; deterministic programs determine facts, prices, risk state, and simulation outcomes. The agent cannot approve its own deployment.

### Rule classification

- **HARD:** required for an executable backtest, research integrity, and/or actual paper/live trade permissions; failing a hard requirement invalidates the corresponding result or blocks an entry.
- **OBJECTIVE:** a desired characteristic to measure and seek through genuine predictive quality, **not** a condition that compels trades, overrides exits, or makes an agent fit results to a target.
- **RECOMMENDED:** added best practices in §7; include when feasible, but never silently represent them as existing code or already-approved entry rules.

## 2. Trading mandate

| ID | Requirement | Classification | Interpretation |
|---|---|---|---|
| T01 | **Buy options only** | HARD | Bullish exposure: buy an eligible NIFTY CE; bearish exposure: buy an eligible NIFTY PE. Closing a long option is a sell-to-close, not option writing. Never initiate naked written/short CE/PE positions. |
| T02 | **No more than five new filled trades per IST trading day** | HARD for execution; OBJECTIVE for discovery | Count a *newly opened position* once at its first entry fill; subsequent partial fills of that same entry do not count as a new trade. A new entry after being flat is a new trade. A rejected/cancelled order, exit, or research-only signal is not a new trade. For a real account, enforce **one account-level maximum** across all strategy IDs/engines (not five per strategy); the existing separate V2/NPT1 implementations do **not** jointly guarantee this. |
| T03 | **Trade count must be natural, never manufactured** | OBJECTIVE | Seek signal persistence and robust entry/exit logic that *organically* produce <=5 trades. Do not tune arbitrary cooldowns, minimum hold durations, composite votes, or thresholds solely to make the report show five trades. The hard cap remains a final risk gate; report signals blocked by it separately. |
| T04 | **Zero trades are acceptable** | HARD research principle | Never force an entry to fill a quota. If nothing has positive expected value, stay flat and report why. |
| T05 | **Aim for ~80% time in a valid long-option position** | OBJECTIVE, not permission to force risk | Measure the occupancy fraction precisely (§3). No artificial holding through reversal, stale data, unfavorable reward/risk, or impending terminal exit just to improve occupancy. If the evidence supports only 20%, report 20%; do not rebrand it as failure of the agent. |
| T06 | **Prefer profitable, sustained opportunities** | OBJECTIVE | Favor net expectancy after costs, robust directional information, defensible exits, lower adverse excursion, and limited unnecessary churn over raw win rate or trade count. |
| T07 | **Preserve the executable premium policy** | HARD default (Rule 8) | At the decision time, buy only an eligible CE/PE whose **available ask is ₹100–₹150 inclusive**, with valid token, expiry, quote freshness, liquidity, lot size and spread. No contract qualifies → no executable entry. A labeled historic ATM diagnostic may use a different policy under Rule 8's pre-existing exception; never mix it into a default-execution result. |
| T08 | **One position at a time for the initial edge-discovery baseline** | RECOMMENDED baseline | Test a single position stream to isolate entry/hold/exit effects. If multi-position or multi-strategy holdings are later studied, report their union-time occupancy and actual shared-capital risk, and keep independent per-strategy research results separate. This is not a claim that every current paper engine already enforces a shared single position. |
| T09 | **Paper first; broker execution separately authorized** | HARD | The agent has no right to route real broker orders or enable a live strategy. Owner-approved paper results and risk-gate review must precede any proposed promotion. |

## 3. Define the 80% holding-time objective mathematically

**Regular NIFTY trading session assumed for reporting:** 09:15:00–15:30:00 IST = **375 minutes** (verify actual exchange schedule/holiday/short session before processing an exceptional day).  
**80% full-session occupancy:** **300 minutes = 5 hours** in a *genuine open long-option position*.

**Primary metric:**

```
SessionPositionOccupancyPct = 100 *
    Duration( UNION of [actual entry fill, actual exit fill) intervals
              clipped to [09:15, 15:30) IST )
    / Duration([09:15, 15:30) IST)
```

- Count **actual filled open-position intervals**, not signal-active, entry-pending, marked-to-market, or exit-requested-without-fill intervals. If an exit remains unresolved, report a lower/upper occupancy bound rather than inventing an exit timestamp.
- Overlapping holdings count only once: **union** of intervals, not summed strategy durations.
- Also report **eligible-entry-window occupancy** against the strategy's declared entry window, but do not substitute that for full-session occupancy.
- For the current V2 09:30–15:00 entry/terminal policy, the principal intended holding window is at most ~330 minutes (from 09:30 to 15:00). Reaching 300 of the full 375 minutes therefore requires approximately **91% occupancy of that 330-minute interval**; this is an **aggressive research aspiration** for a long-option buyer. A delayed exit after 15:00 can occur under the existing pending-exit protocol, but must never be planned or invented to inflate the metric.
- The separate approved/experimental 09:20 with at least ten completed bars variant must be labeled and evaluated separately; no agent may change a study's frozen entry hours merely to meet occupancy.
- At no more than five **non-overlapping** trades, 300 minutes would average **at least 60 minutes held per trade if exactly five trades are taken**; with fewer trades, each would need to last longer. This is arithmetic, **not** a mandatory minimum hold and **not** a reason to refuse valid exits.
- **Do not optimize occupancy directly as a strategy-selection score.** Analyze the achievable occupancy–expectancy–drawdown trade-off, including the opportunity cost of cash exposure and the time decay inherent to long options. A strategy may be rejected even with high occupancy if its net expectancy or tail risk is unacceptable.

## 4. Fixed futures-volume bar contract — mandatory for this research task

1. **Use the current `Fixed13650` / `fixed13650-summary-v1` futures bar clock:** nominal **13,650 units of cumulative futures quantity** per new bar as implemented in the production Adaptive Observer. This is a *futures quantity/volume* threshold, not 13,650 seconds, option contracts, or rupee notional.
2. **Do not substitute** 650, 2,600, 13,000, adaptive-opening-volume, M1 time bars, 15-second bars or dashboard polling intervals as the primary edge-discovery clock. They may be studied only in **separately named comparative experiments** with the baseline frozen and owner-approved scope.
3. **Reproduce production construction exactly.** Inspect current source (e.g. `NiftySignal.AdaptiveObserver/ExactAdaptiveFuturesBarBuilder.cs`, `NiftySignal.Host/Program.cs`) to verify tick ordering, volume increment treatment, bar closure and the handling of a single large update producing multiple split/zero-duration bars at one timestamp. Never reinterpret same-instant sibling bars as independent elapsed time or invent a later executable quote.
4. Make decisions only on **completed, verified, causally available bars**. Preserve `AvailableAt`, bar sequence, same-instant ordinal, tick/source identity, session model/version and build SHA. Distinguish event time from ingestion and processing time.
5. A time window of `k` completed fixed-volume bars is **not a fixed wall-clock duration**. Report both bars and their elapsed seconds; account for rapid bars, slow bars and zero-duration siblings.
6. **Do not leak through aggregations.** Use the exact frozen option basket for a Market Summary window where that metric requires one; do not join the agent feed's *per-bar selected-strike* values into a fictitious continuous exact-contract history. Maintain the same token/expiry/strike for contract-based price and flow comparisons.
7. All new L5/order-book features (e.g. OFI L5, MicroDev L5, **notional-weighted** depth imbalance L5) are **candidate features, not assumed implemented or validated**. Verify market-depth availability, units, formula, levels, coverage and executable-code parity before introducing them to research.
8. Any changed bar clock, source sampling method or metric formula invalidates unqualified comparisons with the previous frozen experiment; create a new version and repeat causal/replay validation.

## 5. The 15 retained backtest rules — authoritative and unchanged in purpose

The rules below preserve the requirements in `docs/BACKTEST_RULES.md` (including its notes). Read and apply the original before running any experiment.

1. **Define the hypothesis before running the test.** State the proposed mechanism, expected impact, baseline, metric(s) and predefined success/failure test.
2. **Change one logical concept at a time.** Do not simultaneously change the signal, volume-bar clock, lookback, entry, strike selection, exit or filters. Keep other conditions frozen for interpretable comparisons.
3. **Prevent every form of look-ahead.** At each decision, allow only data available at that timestamp. Never use future ticks, later ATM choices, later end-of-bar quotes, future MFE/MAE or realized outcomes as entry/exit inputs.
4. **Hold option identity constant for through-time comparisons.** Select an exact contract token and expiry for a window. Never splice successive ATM contracts into one continuous synthetic series.
5. **Enforce valid history and source quality.** No signal during warm-up or when required bars, quotes, books or metrics are missing, unverified, invalid or stale. Never fabricate missing data or replace a missing contract silently.
6. **Separate research layers.** Analyze (i) underlying directional information, (ii) option-price translation, (iii) entry quality, (iv) exit/hold lifecycle and (v) execution and costs separately. A winning trade alone does not prove its signal predicts direction.
7. **Evaluate prediction before P&L.** Measure forward NIFTY/futures direction, magnitude and matched-control separation before examining options behavior and net executable trade results.
8. **Use realistic option selection. RETAINED EXPLICITLY.** For a normal executable BUY simulation, select an eligible CE or PE with **₹100–₹150 ask premium at the entry decision** using only then-available information. Do not automatically assume ATM. If none qualifies, record an unavailable opportunity; do not substitute or invent a trade. **Historical exception retained:** some documented, explicitly labeled ATM-execution experiments in `docs/VolumeCandle_0DTE_Findings.md` use ATM instead. Such runs are a *different execution-policy experiment*, not evidence that Rule 8 was removed or that the new agent may silently bypass it.
9. **Use realistic fills and costs.** Real observed entry/exit quote boundaries; approved bid/ask/LTP fallback semantics where applicable; exact lot/quantity, spread, slippage, fees, trading cutoffs, required exits and position management. Diagnostic mark-to-market is **not** executable P&L.
10. **Prefer fewer, higher-quality trades.** Do not reward entry count. Track new filled trades/session and investigate churn; allow zero trades. For this mandate the maximum is **five new filled trades per account-day**, with no artificial quota.
11. **Analyze MFE and MAE.** Track each trade's maximum favorable/adverse excursion, time to MFE and giveback. Do not use a future excursion to choose an entry or exit unless converted into a separately defined, forward-valid hypothesis.
12. **Condition analysis on real DTE.** Report expiry-day/low-DTE versus longer-DTE results and consider theta, volatility, Greeks, premium and liquidity; never pool different DTE regimes without reporting the split.
13. **Use controls and independent sessions.** Compare with direction-held and movement-matched controls where applicable. Treat each trading date as an independence unit; show session-by-session outcomes, not just pooled events.
14. **Isolate exit changes from altered opportunities.** For an exit experiment, first compare *exact same historical entries* with the baseline exit; only then run a full sequential simulation to expose opportunity-set effects.
15. **Protect design, validation and sealed OOS.** Keep splits separate and immutable. Once OOS is viewed, it is consumed and may not be recycled for tuning the revised strategy. Record and retain negative experiments; do not repeatedly adjust filters until a past day looks profitable.

## 6. Additional existing project principles — retained

1. **Source/code verification:** Verify formulas, data lineage and execution behavior in the current code before stating a result. Do not infer from a metric name or historical design description.
2. **Metric-first research discipline:** Study candidate features individually before combining them. Formulas, signs, normalizations, units and thresholds are explicit hypotheses until checked empirically. Reject an unsupported sign rather than flipping it based on intuition.
3. **No speculative numeric cutoffs:** Use predeclared, causally computed session/window/rank/DTE-conditioned thresholds for research if genuinely justified. Do not fit arbitrary numbers to past P&L; architectural constants like the fixed bar volume are different from learned trading thresholds.
4. **No rescue-gates during single-metric evaluation:** Do not add regime, confirmation, voting, or reversal filters to make an individually weak metric look predictive. Study those filters independently first.
5. **Avoid duplicated evidence:** Quantify redundant signals (OFI, microprice, depth imbalance, enriched delta, OI, basis, PCR, IV, residual), and do not double-count related measures as independent corroboration.
6. **Separate strategy families and their execution contracts:** V2 currently uses long CE/PE, simulated ask/bid fills, verified completed bars, no automatic same-step reversal, optional explicit exits and a 15:00 terminal attempt. NPT1 has its *own* clock, exit/reversal semantics and risk scope. Never conflate their backtests or claim they are one shared portfolio.
7. **Fail closed:** A gap, unverified strike/bar, unresolved token, stale/invalid quote, untrusted book, processing lag, journal fault or missing risk state cannot produce a new executable entry. Missed signals are not back-filled later as if traded on time.
8. **Risk first:** Configured daily loss, max new entries, capital, maximum positions, quote validation, kill switch and terminal liquidation take priority over all research or model confidence; preserve restart and ledger reconciliation correctness.
9. **No profit claims on thin evidence:** A single day's or single week's positive P&L does not establish edge. Retain dated negative findings and independently repeat analysis across sessions.
10. **Build/replay parity:** Before promoting a metric or trading-rule change, verify deterministic replay, recovery, timestamps, frozen strategy config, full regression and reproducible evidence. Use existing NSE parity and crash tools; never claim success if an evidence-required test was skipped.

## 7. Good-to-have rules for the autonomous AI agent (recommended, not yet an entry strategy)

### A. Discovery discipline

- **A1 — Hypothesis registry:** Store `hypothesisId`, research question, input dataset checksum, code/build SHA, metric formula version, known assumptions, expected direction, and evaluation plan *before* running the experiment.
- **A2 — Fixed search budget:** Pre-register a bounded set of candidate families and variations, and retain all attempted tests. Prevent thousands of hidden iterations from producing a cherry-picked champion.
- **A3 — Baselines and negative controls:** Compare with direction-preserving baselines, unconditional drift, matched-session/time/DTE samples, randomized labels, and intentionally nonsensical features to detect leakage or mistaken statistics.
- **A4 — Multiple-testing awareness:** Use appropriate corrections/deflated expectations for all tried candidates. Report confidence intervals using **date/block-level** resampling, not independent-bar assumptions.
- **A5 — Preserve causal experiment splits:** Discovery, validation and untouched forward/OOS are separated by *whole dates*; purge/embargo adjacent training labels when prediction horizons overlap. Never expose sealed OOS performance to the hypothesis-generating agent.
- **A6 — Regime sensitivity:** Report results by trend/chop, high/low volatility, DTE, session time and trading activity. Do not introduce those gates until their predictive contribution is separately demonstrated.

### B. Long-option hold/exit research

- **B1 — Treat holding time as a subject of research:** Test *forward-valid* hold/exit hypotheses using price evolution, flow persistence/decay, option confirmation, spread/liquidity, IV/theta and risk. **No minimum hold or forced exposure to attain 80%.**
- **B2 — Separate entry and holding edge:** Investigate whether a sound entry can withstand normal counterflow and whether early exits leak valid trend returns. First compare same-entry exit outcomes (Rule 14); then full sequential results.
- **B3 — Distinguish active-trade occupancy and executable opportunity:** A position whose exit could not fill is **unresolved execution risk**, not proof that staying invested was profitable.
- **B4 — Penalize time spent in losing or untradeable exposure:** Alongside 80% occupancy, report exposure-weighted drawdown, adverse excursion, positive/negative occupancy, theta/IV contribution when measurable, and risk-adjusted net expectancy.
- **B5 — Opportunity cost:** Report what was missed while a position was open, and whether alternative entries would truly have been allowed by the portfolio's position/capital state. Do not assume hindsight switching.

### C. Integrity and release quality

- **C1 — Dataset coverage manifest:** Report dates, ticks, bars, traded tokens, expiry, quote-age distribution, missing/UNVERIFIED flags, trading halts and data-version changes. Do not hide excluded sessions.
- **C2 — Exact-contract price path:** Freeze expiry/strike/token at each intended entry and use later quotes for that same held token, including after the ATM basket moves; never infer an exit from a replacement strike.
- **C3 — Fill sensitivity:** Report base costs and stress scenarios (worse spread/slippage, lower executable fill rate, realistic latency), without changing the frozen primary outcome after seeing the result.
- **C4 — Restart parity:** Check uninterrupted vs restart/replay results at the metric, frame, signal, fill and portfolio-state level. Hash and compare canonical payloads where available.
- **C5 — Account-level risk interoperability:** A shared five-entry limit and shared capital/exposure must be verified before **combined** strategy live trading. V2's per-strategy `maxDailyTrades=5` alone is not sufficient; NPT1's optional global limit covers only its own paper run.
- **C6 — AI is not an execution authority:** No LLM-generated SQL writes, migration, strategy activation, VM deployment, broker submission, synthetic quotes or fabricated test evidence. Require explicit owner review before promotion.

## 8. Required autonomous research workflow

1. **Audit data and version.** Inspect code and a dataset manifest; validate fixed-13,650 bar construction, causal times, contracts, volumes, data gaps, quality and source SHA. Stop or narrow scope on critical gaps.
2. **Formulate hypotheses.** Researcher proposes a *small* pre-registered group of economically interpretable ideas about futures price/flow, L1/L5 book state, option confirmation, regime, or hold/exit behavior. State expected direction and falsification criteria. No automatic strategy activation.
3. **Test prediction separately from trading.** Deterministically compute forward futures responses and appropriate controls at predeclared horizons, using only past/available inputs at decision time. Reject weak/non-robust signals.
4. **Test option translation.** Simulate a single long CE/PE, using Rule 8 ₹100–₹150 eligible ask, held exact token, genuine later fill quote, spread, time window, costs, risk and no fictional fills. Separate unfilled, unresolved, or censored opportunities.
5. **Investigate sustainable holds.** Evaluate holding/persistence exits against the same entries before sequential retesting. Report genuine occupancy, forward expectancy, drawdown, MFE/MAE and theta/IV sensitivity. Do not optimize to 80% mechanically.
6. **Validate honestly.** Use separate validation dates; apply selection-bias controls; freeze candidates before untouched OOS or prospective paper evaluation; do not retune on OOS outcomes.
7. **Independently review.** A second reviewer/tool verifies causal data, exact executed policy, code SHA, test ledger, reproducibility and major failure cases before presenting any candidate for approval.
8. **Report both discoveries and failures.** Rank only evidence-backed hypotheses; do not invent an edge if none exists. No code/config/VM mutation without owner authorization.

## 9. Required report for every candidate (no exceptions)

Provide at minimum:

| Category | Required evidence |
|---|---|
| Identity | Hypothesis ID, formula, research date, source repository SHA, data/version hash, strategy config SHA |
| Clock | `Fixed13650`, exact bar availability sequence, number of completed/verified bars, handling of same-instant split bars |
| Coverage | Dates and DTE groups; per-feature missingness, quote freshness, exclusions, exact token continuity |
| Prediction | Signed forward futures movement, matched controls, intervals, independence unit and tested horizons |
| Execution | CE/PE, chosen exact contract, ₹100–₹150 ask eligibility, signal time, genuine later entry/exit bid/ask, fees/slippage/fill rejections |
| Trades | Per-session **new filled entries**; account/strategy counts separately; simultaneous signal counts; rejected and skipped signals |
| Occupancy | Union-time full-session %, minutes, entry-window %, per-trade hold durations; target 300 minutes disclosed as aspiration |
| Risk | Net expectancy per trade and per session, losses, drawdown, MFE/MAE, time-to-MFE, unresolved positions, adverse outcomes |
| Robustness | Session-level distribution, DTE/regime stability, sensitivity to spread/latency/costs, multiple-testing context |
| Reproducibility | Re-runnable command, frozen parameters, output manifest, evidence checksums, all attempted hypotheses including failures |
| Decision | `REJECTED`, `INSUFFICIENT_EVIDENCE`, `RESEARCH_CANDIDATE`, `PAPER_VALIDATION_CANDIDATE` or `PROSPECTIVELY_VALIDATED`; never "proven profit" |

### Explicit comparison table for the 80%-occupancy aspiration

For each tested candidate, show **net expectancy vs. full-session occupancy** (rather than sorting primarily by occupancy). A stable 35%-occupancy strategy may be more economically defensible than a losing 80%-occupancy strategy. Do not conflate "80% time in a position" with "80% win rate" or "80% market participation through options delta."

## 10. Implementation mapping and known gaps in NSE (verified vs proposed)

| Concern | Existing source/contract | Current implication |
|---|---|---|
| Fixed futures clock | `NiftySignal.Host/Program.cs`, `ExactAdaptiveFuturesBarBuilder.cs`, `docs/AGENT_FEED.md` | `Fixed13650` is the current default for **new** adaptive sessions. Historical frozen sessions may retain another clock; verify rather than mix. |
| Historical research safeguards | `docs/BACKTEST_RULES.md` | All 15 rules exist; preserve them and adopt this mandate alongside them. |
| Former trade-count prose | `CLAUDE.md`, `AGENTS.md` | The "5–10 trades/day" goal was retired at adoption (2026-11-24) and is kept there as historical context only. Legacy `MaxTradesPerDay: 30` defaults in `NiftySignal.Host/appsettings.json` (lines 78, 103) are unchanged runtime config and are **not** aligned with this mandate; that is a documentation-versus-enforcement gap. |
| Long-option-only V2 | `NiftySignal.PaperEngineV2.Core/Config/StrategyConfigParser.cs`, `NiftySignal.PaperEngineV2.Execution/StrategyRuntime.cs` | Buy CE/PE only and sell to close; V2 strategy JSON is paper-only. |
| V2 trade cap | `StrategyRuntime.cs`, `paper-engine-v2-strategies/*.json` | Currently `maxDailyTrades=5` **per V2 strategy**, not one shared account-wide gate. |
| NPT1 scoped cap | `NiftySignal.Trading.Core/Risk/ScopedRisk.cs`, `NiftySignal.Trading.Live/PaperLiveOptions.cs` | Optional NPT1 `Risk:Global:MaxTradesPerDay` exists inside that paper run; does not automatically cover V2. |
| Agent dataset | `docs/AGENT_FEED.md`, `AgentSnapshotService`, `AgentFeedWriter` | Completed-bar API/JSONL exists, but contract histories and full tick-level execution require separate verified read-only sources. |
| Session/exit time | V2 strategy JSON and `StrategyRuntime.cs` | Baseline entry 09:30–<15:00; terminal exit requested at 15:00, possibly pending. `next-0920` variants are separate configs. |
| Research findings | `docs/METRIC_EVALUATION_PLAYBOOK.md`, `docs/VOLUME_BAR_FINDINGS.md`, `docs/REVIEW_FINDINGS.md` | Preserve historical results and negative tests; they are not automatically evidence for the fixed-13,650 current clock. |

## 11. Agent's final instructions

- **Never** change the 13,650-unit futures clock in the primary edge-discovery task.
- **Never** remove or silently bypass Rule 8's ₹100–₹150 ask-premium contract selection for executable BUY-option studies.
- **Never** force trades to reach five, force a minimum holding period to reach 80%, or optimize a losing strategy into a good-looking historical fit.
- **Always** distinguish hard new-entry maximum (**five account-wide per IST date**) from the softer research goal (**naturally few, sustained opportunities**) and occupancy aspiration (**300 of 375 session minutes when defensible**).
- **Always** prefer a clear `NO EDGE ESTABLISHED` result over a statistically unsupported candidate.
- **Always** preserve all 15 pre-existing backtest rules, frozen baselines, OOS integrity, and risk/approval boundaries.


## 12. Explicit agent decision contract: discover, measure, and falsify

### 12.1 Hard constraints versus soft research objectives

The discovery agent **must not confuse an objective with a signal condition**:

| Topic | Discovery behavior | Execution / operational gate |
|---|---|---|
| Max five trades | Find and compare mechanisms that **naturally** yield 0–5 qualifying filled entries/day, without adding a cosmetic top-five rank cutoff, arbitrary cooldown, minimum duration, or retrospective best-trades selector. Report the raw strategy frequency first. | A separate **hard account-wide maximum of five new filled entries** must block excess real orders; because NPT1/V2 do not currently share one global account ledger, do not claim it is already guaranteed across both. |
| 80% in-position time | Discover conditions supporting an extended, justified long-option hold. Report actual position-union occupancy and occupancy/return trade-offs, with no guaranteed target. | Never force an entry, prevent a valid exit, overrun the actual session terminal rules, ignore liquidity, or override loss limits to meet exposure. |
| Fixed 13,650 futures volume | Build every primary historical hypothesis on the actual `Fixed13650` completed, verified **futures** bar sequence. | Do not silently switch clocks or resample snapshots to a different decision clock. |
| ₹100–₹150 Rule 8 | Predict futures first; only after the signal survives a prediction check, select an eligible buy-option contract in the prescribed band and simulate execution. | No eligible real ask/verified contract/valid execution => unavailable entry, not an invented fallback. |

**Do not select the five historically most profitable trades per day.** That is hindsight, not a deployable entry rule. Do not set an entry threshold merely by sorting today's complete-session candidate P&L; this leaks the future. The agent must report how a live, causal selection would actually behave.

### 12.2 Agent separation of duties

- **Research planner (Claude):** examines data contracts, formulates a small preregistered hypothesis set, names alternatives and falsification tests, decides which deterministic *approved* query/runner to request. No trading authority.
- **Data integrity auditor (deterministic, with Claude commentary):** verifies date/time zone, availability timestamp, builder version, bars/ticks/coverage, source-book consistency, option contract identity, provenance, OOS eligibility, and quote age. Can veto a result.
- **Signal evaluator (deterministic):** computes exact formulas, causally defined rolling windows, forward futures outcomes, control samples, effect sizes and intervals; never asks an LLM to calculate historical labels from screenshots.
- **Execution simulator (deterministic):** converts a predeclared directional rule into buy-CE/buy-PE attempts using unchanged execution contract, later genuine quotes, costs, risk and recorded rejections.
- **Independent validator/reviewer:** checks session splits, multiple testing, exact parameter freeze, replay parity, net-cost sensitivity, and report integrity. This can be a separate Claude reviewer but the judgments must rest on reproducible program outputs.
- **Human owner:** approves any new dataset creation, protected OOS unsealing, source/config edits, paper activation, branch merge or broker-live promotion as applicable.

A multi-agent arrangement is optional; **start with one orchestrator and deterministic tools**. Splitting Claude into four agents does not create statistical independence if they share or leak the same OOS data.

### 12.3 Minimal tool contract to implement in a subsequent, separately approved phase

Propose tool interfaces, but do not assume they exist merely because they are named here:

| Proposed tool / command | Inputs | Required output / safeguards |
|---|---|---|
| `inspect-dataset` | date range, source alias | immutable manifest of tick dates, bar model, volumes, coverage, quality, expiry, token and SHA; read-only |
| `inspect-metrics` | feature IDs and versions | formulas, units, signs, availability lags, null semantics, L1/L5 feasibility |
| `register-hypothesis` | ID, formula, prediction horizon, control, test budget, dataset split | append-only audit artifact in approved research location; never production tables |
| `evaluate-forward-response` | preregistered ID, train dates, horizons | per-date causal forward price outcomes, baselines, excluded bars, statistical uncertainty |
| `simulate-long-options` | frozen signal/exit spec, validation dates, cost version | exact token trades; real bid/ask; fills, rejections, unresolved states; shared logical book for occupancy |
| `review-robustness` | immutable run IDs | DTE/regime/time splits, test count, negative controls, bootstrap, sensitivity, leakage checklist |
| `render-research-report` | accepted run/manifest IDs | machine-readable and human-readable report with evidence, failures and explicit no-edge outcome |

No tool may accept raw arbitrary LLM-composed SQL as a production query. Prefer parameterized read-only commands with whitelisted datasets and bounded output. Market-data source connections should use least-privilege read-only roles; use disposable research databases only with explicit owner approval.

### 12.4 Bounded discovery cycle

1. Select the available **design-only** trading dates and freeze exact source build/dataset checksums. Any prior examined OOS date is marked `CONSUMED` and never described as fresh OOS.
2. Register a small hypothesis batch (recommended 5–10 *distinct mechanisms* per cycle; this is an efficiency limit, not an entry threshold), with metric family, sign prediction, causality, forward horizon, control and rejection condition.
3. Reject hypotheses that cannot be computed from trustworthy L1/L5 data or exact continuous contracts. Do not silently repair mixed books or blend different option tokens.
4. Run deterministic predictive tests. Report effect sizes, confidence intervals and per-session distribution, not only correlations, win rate or pooled counts.
5. Advance only credible predictions to the **frozen Rule 8** long-option execution test; keep option selection, entry price, exit price, session cutoff and costs consistent across candidates.
6. Investigate entry/hold/exit contributions separately, respecting same-entry comparisons and then realistic sequential opportunity-set simulation.
7. Report natural signal frequency, actual new filled entries, **full-session union occupancy**, returns and drawdowns. Compare against simple exposure-matched buy-and-hold and selective-trade controls where meaningful; do not create an exposure-only 'winner'.
8. Apply a predeclared validation test; count all hypotheses and variations tried; reject unstable results and never re-tune on consumed OOS.
9. Produce a reproducible evidence package and an explicit decision; do not alter existing live strategy files or running systems.

## 13. Report contract and stop / promotion gates

### 13.1 Required artifact structure for an approved future research run

- `manifest.json`: experiment ID, git SHA, program version, input hashes, session list, split labels, futures clock, option execution model, research-budget count, creation time and source-time zone.
- `hypotheses.jsonl`: append-only proposed hypotheses including rejected/invalid tests, preregistered success criteria, distinct logical variations and data access history.
- `signal_outcomes.csv`: causal decision event, verified bar, fixed contract or feature identity, prediction horizon, direction, forward movement, control sample, data quality and exclusion reason.
- `trade_attempts.csv`: decision timestamp, next-eligible execution timestamp, selected CE/PE token/expiry/strike, ₹100–₹150 ask eligibility, quote age, fill/reject reason, quantity, spread, fees, exit, P&L.
- `session_summary.csv`: date, DTE, trades, raw signal count, cap-blocked count, rejected entries, session occupancy minutes and %, average/median hold, net P&L, MFE/MAE, drawdown, unresolved executions.
- `research_report.md`: hypotheses, method, evidence, negative results, uncertainty, sensitivity, and one allowed status (`REJECTED`, `INSUFFICIENT_EVIDENCE`, `RESEARCH_CANDIDATE`, `PAPER_VALIDATION_CANDIDATE`, `PROSPECTIVELY_VALIDATED`).

Artifact names above are a **proposed schema**, not evidence that these files or tools already exist. Obtain owner authorization before creating new persisted source-derived research datasets (per `CLAUDE.md`).

### 13.2 Stop rules

Stop the relevant experiment and report a blocker, instead of inventing a favorable answer, when any of these occur:

- The available dataset lacks stable time ordering, bar verification, coherent L1/L5 depth, necessary futures information or a declared source clock.
- Market-state metrics come from a moving option strike but are being treated as one fixed contract over time.
- Forward returns, available option quotes, held-token exit prices, or data labels require future information not available at the decision instant.
- A validation date has been exposed to training/tuning and there are no newly untouched dates to justify an OOS claim.
- Recovered bar/fill sequence differs from uninterrupted replay or quotes and fills are being synthesized.
- Required risk controls, cost schedules or precise execution semantics are unknown. Report a predictive study only, not a simulated net trading edge.

### 13.3 Promotion ladder

1. **Idea:** economically interpretable, not tested.
2. **Predictive research candidate:** futures movement separation found in design data with controls.
3. **Executable research candidate:** deterministic Rule-8 long-option simulation with realistic fees and complete result audit.
4. **Validation candidate:** frozen rules pass whole-session independent validation and robustness reviews.
5. **Paper-validation candidate:** explicitly owner-approved configuration, verified replay and safety tests, prospective paper run.
6. **Live consideration:** **requires a separate owner decision and implementation** of broker authorization, shared account-level risk, kill switch, broker reconciliation and operational audit. Research agent has no authority here.

**No stage guarantees profitability**. A candidate failing at any stage is rejected or remains insufficiently evidenced. No simulated win rate or 80% position occupancy may bypass the ladder.

## 14. Claude Code skill and project-instruction integration — implementation policy

1. Store this complete mandate **once** under `docs/NSE_EDGE_DISCOVERY_MANDATE.md`. Never paste hundreds of duplicate lines into `CLAUDE.md`, `AGENTS.md`, a skill or individual tool prompts; use concise references.
2. Preserve the independent, historical `docs/BACKTEST_RULES.md` and its 15 rules, and ensure their semantics remain unchanged. If current files conflict in a high-level goal, prefer a clearly declared **owner-approved new mandate** after adoption; do not rewrite frozen experiments or old results.
3. Project-root `CLAUDE.md` and `AGENTS.md` should gain a short, consistent pointer to this mandate for **edge research and any trading-rule modification**, superseding only outdated 5–10-trade aspirations. Edit these files only within owner-approved documentation changes, and show exact diffs.
4. Create **one** reusable project skill at `.claude/skills/nse-edge-discovery/SKILL.md` when its workflow is repeated. It must reference the mandate and backtesting rules instead of duplicating them, outline the eight-stage workflow, block auto-trading and scope the analysis to fixed-13,650 bars. Use supported YAML frontmatter from current Claude Code documentation; manual invocation is preferable for potentially expensive research.
5. Reconcile existing `.claude/skills/metric-review` and `.claude/skills/vm-deploy-check`; **do not replace or merge them** with the new research skill. Determine whether `.agents/skills/nse-edge-discovery` is useful for the repo's other agent consumers; if mirrored, make one canonical body and a minimal consumer-specific wrapper to prevent drift.
6. Skill instructions are **not executable safety enforcement**. Enforce option direction, account-wide trade cap, quote/contract validity, data isolation and broker prohibition in deterministic code at the relevant boundary before any live use.
7. No skill may silently rewrite a source metric, strategy JSON or live config when faced with an unavailable tool. Any proposed research-tool implementation is a separate approval-gated engineering task.
8. Perform a non-destructive validation pass: links/paths resolve; frontmatter parses; original 15 rules still exist; skill is discoverable; instruction files agree; no changed runnable code/config; no secret or connection-string exposure; `git diff --check` passes.
9. **No commits, pushes, merges, SQL migrations, paper or broker activation, or VM deployment** without explicit owner approval. Repository documentation/skill scaffolding may only be created when the owner has authorized that scoped task.

## 15. Final acceptance checklist

- [ ] `Fixed13650` is frozen as the **primary futures bar** for edge research; historical clock/version variations are labeled.
- [ ] All 15 backtesting rules survive without weakened causal, quote, contract, OOS or sign-validation obligations.
- [ ] Rule 8 remains **eligible buy CE/PE at ₹100–₹150 available ask** (or a distinctly labeled historical execution-policy variant).
- [ ] Maximum **five new filled account-wide entries/day**, no forced five-trade quota or hindsight top-five selection.
- [ ] 80% objective means **300 of 375 full-session minutes in genuine filled long-option positions**, union-counted; no forced holds/exits.
- [ ] P&L, risk, theta/IV effects and missing execution evidence outrank occupancy and frequency aspirations.
- [ ] Existing V2 per-strategy and NPT1 scoped limits are **not incorrectly claimed** to enforce a combined five-trade account limit.
- [ ] Claude hypothesis planning is separated from deterministic feature calculation, execution simulation, statistical validation and human promotion decisions.
- [ ] Reproducible negative results, consumed OOS dates and all tried variants are retained.
- [ ] Only docs/skills approved for this phase are modified; no existing source code, deployed config, trading data or live accounts are touched.

---

**Adoption note:** This is a complete proposed standalone mandate file. It does not itself change `CLAUDE.md`, `AGENTS.md`, strategy JSON, settings, or deployed behavior. On approval, link it from existing instructions and add deterministic tests for an account-wide five-entry cap **before** relying on that cap in combined multi-engine execution. The 80% occupancy aim is a hypothesis-testing objective, not a return or exposure guarantee.

---

## 16. Adopted research provisions from the 2026-11 dataset audit (added at adoption)

These provisions add scope to §§1–15. They do not rewrite historical experiments and do not change production behavior. Data lists are the **provisional** partitions of the local research manifest (`nifty_research_manifest_v1.json`, generated 2026-11-24 from the local `niftysignal_vm_copy` restore; its permanent location is an open owner decision, see §16.9).

### 16.1 Dataset and provisional partitions

The primary universe is **34 clean futures sessions**. Sessions with a tick gap of 60 s or more, a late start or an early end (2026-09-04, 09-08, 09-09, 10-28, 11-20) are `restricted_robustness_only` and stay outside the primary dataset. 2026-09-05 and 09-07 are absent from the main database and excluded.

| Partition | Sessions |
|---|---|
| Development (15) | 2026-09-10, 09-11, 09-15, 09-16, 09-17, 09-18, 09-21, 09-22, 09-23, 09-24, 09-25, 09-28, 09-29, 09-30, 10-01 |
| Intermediate validation (4) | 2026-10-05, 10-07, 10-08, 10-09 |
| Forward validation candidates (15) | 2026-10-12, 10-13, 10-14, 10-15, 10-16, 10-26, 10-27, 10-29, 10-30, 11-02, 11-03, 11-04, 11-05, 11-06, 11-23 |

- The 22-session `nifty_dataset_v2` (09-04..10-09) is **not** equivalent to the Development partition: it includes three restricted sessions and the intermediate sessions.
- **Per-date exposure classes (ADR-004, not a blanket label):** dates through 2026-10-01 are **consumed** (09-22 and 09-24 were OOS in earlier research; 09-28 was seen in the 2026-10-01 interim OOS look; 09-29, 09-30 and 10-01 were sealed under ADR-002 and consumed by interim OOS looks #1 and #2, rule 15). They are discovery data and can never support a claim of out-of-sample performance. 10-05..10-09 are `uncertain_historical_exposure`. 10-12..11-23 are `reserved_forward_incomplete_evidence`, except 11-04 which is `known_operational_exposure`. Sessions collected after a strategy freeze are `prospective_validation_candidate`.
- **Known exposure of 2026-11-04:** the owner requested a V2 `EntryRejected` audit for that day (`docs/V2_OBSERVABILITY_HANDOFF.md` §10). Treat it as operationally observed, not clean.
- 10-05..10-09 carry the Phase-1 label `Unknown` and were used in diagnostics and exported into dataset v2.
- 10-12..11-23 have no recorded analytic reference, but `session_ledger` was never built, so non-exposure is unprovable. Describe them only as "no recorded exposure".
- Genuinely new sessions after the strategy freeze are the only valid prospective validation.
- **The discovery agent must not read intermediate or forward performance outcomes** while generating or optimizing hypotheses. Enforce this with deterministic dataset access (a manifest-driven allowlist in the research tools), not with prompt text alone. Until that tool exists no experiment may run.

### 16.2 Split-event safeguards (canonical `Fixed13650` bars unchanged)

- Keep production bars exactly as built, with sibling and zero-duration bars. Never collapse or drop them in the canonical dataset.
- Use the per-bar metadata (`bar_event_meta_<date>.csv`: `event_id`, `sibling_ordinal`, `sibling_count`, `zero_duration`, `bar_source_tick_count`, `bar_max_tick_share`, and for windows of 3/5/10 bars `independent_events`, `max_event_share`, `dominated`) to tell apart independent source events, split-bar siblings, zero-duration bars and event-dominated windows (one source tick supplying more than 50% of window volume).
- Sibling bars are **not** independent evidence of sustained pressure. Every candidate must report results with and without event-dominated observations.
- Sessions with heavy single-event dominance (10-bar windows dominated ≥ 10 times): 2026-09-29, 09-30, 10-01, 10-26, 11-06.
- No simulated decision or fill may occur between sibling bars of one source event (same `AvailableAt` and source tick). A fill needs a quote strictly newer than the decision `AvailableAt` plus declared latency.

### 16.3 Research session rules (baseline)

| Item | Rule |
|---|---|
| Earliest entry | 09:30:00 IST, subject to warm-up (completed verified bars) |
| New entries | none at or after 15:00:00 IST |
| Closure | every position must be closed by **15:10:00 IST**. Exit decision at 15:00:00 at the latest; fill at the first strictly newer, fresh, two-sided bid. No valid bid by 15:10 → record `UNRESOLVED`, never an invented fill |
| Clock | `Fixed13650`, 13,650 futures units |
| Instrument | NIFTY CE/PE buy only (sell-to-close) |
| Selection | Rule 8: ₹100–₹150 available ask |
| Positions | one at a time for the initial baseline |
| Cap | at most five new filled trades per session as a final gate. Report the uncapped natural signal frequency separately |
| Zero trades | acceptable |
| Occupancy | 300 of 375 regular-session minutes is an aspiration, only where economically justified; never force trades or holds |

**Difference from V2 production.** V2 requests a terminal exit at 15:00 and keeps a pending exit retrying with an undefined cut-off (`docs/PAPER_ENGINE_V2_DESIGN.md`, `StrategyRuntime.cs`). The research policy adds the hard 15:10 closure deadline and the `UNRESOLVED` outcome. Neither changes production behavior.

### 16.4 Research execution model versus production behavior

- **Production (existing, unchanged):** V2 evaluates pending entry fills only when a completed volume-bar frame is processed (`StrategyRuntime.cs` lines 128–130, `FillPendingEntry`). A frame holds one quote per token per bar. With `entryOrderLifetimeMs` 60,000 an order therefore expires whenever the next distinct bar ends more than 60 s later.
- **Verified effect (in-memory replay of 8 sessions, 4,248 dynamic-basket decisions, production quote rules):** 52.6% filled at a later bar and 47.4% expired, while a causally available strictly newer two-sided quote existed in every case, with median delay about 0.4 s and 95th percentile about 1 s. The expiry is caused by the evaluation coupling to bar completion, not by a lack of option quotes.
- **Intended research model:** completed `Fixed13650` bars make market-state decisions; fills use option quotes by tick, causally available (`AvailableAt`), strictly newer than the decision plus a declared latency, fresh, two-sided and within the spread limit, all-or-none, ask plus slippage on entry and bid minus slippage on exit. Displayed L1 size is not proof of executable liquidity. Latency and slippage are declared parameters with a sensitivity sweep (for example 0, 250, 500, 1000 ms), not the production placeholders.
- **Do not lengthen the order lifetime to raise fill rates.** Report the production-parity bar-coupled result as a separate labeled run beside the tick-level model.

### 16.5 Expiry and calendar

Derive weekly expiry from the instrument master, never from a fixed weekday. The local data shows holiday-shifted Monday weeklies (2026-10-19, 11-09, 11-23) and 11-23 is also the futures expiry day. `NiftyResearcher/config/calendar` currently lists a single 2026 holiday and a Tuesday-only rule, so it must not be used for these dates. Expiry-day sessions (2026-09-08, 09-15, 09-22, 09-29, 10-13, 10-27, 11-03, 11-23) must be reported as a separate DTE regime (rule 12).

### 16.6 Dynamic basket and fixed-contract eligibility

Fixed-contract execution research does not depend on a 95% freshness threshold; coverage is reported per date, not used as a disqualifier. Dynamic ATM±2 basket research is limited to sessions with no missing, unlisted, stale or one-sided minute between 09:30 and 14:59 (30 of the 34 primary sessions; 10-01, 10-08, 10-15 and 11-05 are partial and carry exact missing intervals in the manifest).

### 16.7 Hypothesis cycle

Each cycle registers a small preregistered budget (5–10 distinct mechanisms), reports every attempted test including failures, and may end with `NO EDGE ESTABLISHED`. Hypotheses must be economically interpretable (directional information, persistence and decay of pressure, absorption and reversal, incremental option confirmation, entry timing, position lifecycle, sustainable holding, exit and invalidation). Replaying old rules or searching metric combinations for historical profit is not a hypothesis.

### 16.8 Governance (ADR-004, adopted 2026-11-24)

Owner-approved: `discovery_through` = 2026-10-01 and `sealed_from` = 2026-10-05 in `NiftyResearcher/config/holdout.json`, recorded in `NiftyResearcher/docs/decisions/ADR-004-sealed-from-2026-10-05.md` (previous values 2026-09-25 / 2026-09-29, ADR-002 preserved). This aligns the repositories: the Phase-1 contract (Amendment 1) already labels all sessions through 10-01 Development. Intermediate (10-05..10-09) and forward (10-12..11-23) sessions stay sealed until an explicitly approved evaluation of a frozen, pre-registered hypothesis. Both changes are uncommitted local edits until the owner commits them. PR-001's formal window now starts at 2026-10-05 and still needs a new or amended pre-registration.

### 16.9 Artifact locations

Approved location: `D:\Projects\Research-data\nifty_research_v1\` (outside Git). `dev/` holds the only data the discovery agent may read; `sealed/` holds everything else and must not be read during discovery; `provenance/` holds queries, harness sources, source-build identity and checksums; `ledger/` holds the hypothesis ledger. Only tooling and documentation live in the repository (`tools/NiftyResearch/`).
