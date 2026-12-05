# N=2 persistence experiment: pre-registration addendum (EXPLORATORY, data-dependent)

Written and committed **before** any N=2 session was run. Branch `research-standalone-metrics`. Follows `STANDALONE_METRICS_PREREGISTRATION.md` (frozen rules, unchanged) and `PERSISTENCE_DIAGNOSTIC.md` (the proposal).

## 0. Status and labelling

- **Exploratory and data-dependent.** The variant, the metric, the reference and N=2 were all chosen after looking at the same 17 sessions (the baseline was the closest variant in the standalone matrix; N=2 was proposed from the persistence statistics of those sessions). Any positive result is therefore a hypothesis, not evidence; it cannot be validated on these sessions.
- The 17 sessions (2026-09-08 … 2026-10-01; 2026-09-04 excluded by the coverage gate) remain **Development** data. No Validation data are used or created.
- One comparison only: N=2 against N=1. No sweep over N, no other metric, reference, interpretation, filter, size, cost, latency or exit setting. No metric combination, no persistence infrastructure, no deployment, no broker orders. CP6.2 stays paused. The relative CE–PE flow and straddle studies are untouched.

## 1. Variants

| Id | Meaning |
|---|---|
| `futstrict.prev15.cont` | baseline N=1: futures rolling strict ratio, Prev15 reference, continuation (Positive → CE, Negative → PE). Identical to the standalone variant. |
| `futstrict.prev15.cont.p2` | same signal, entry only after **N=2** confirming bars |

## 2. Frozen N=2 semantics

1. Signal state per completed bar is unchanged (same state machine: valid reading, warm-up ≥15 prior valid readings for Prev15, Neutral on exact equality, current reading excluded from the reference).
2. A bar *qualifies* when it is **ready** (`BarInfo.Ready`), has a valid metric and reference value, and its state is Positive or Negative. The confirmation counter counts consecutive qualifying bars **with the same state**: the crossing bar is 1, the next completed bar 2.
3. A neutral, undefined, invalid or not-ready bar resets the counter to 0; an opposite state resets it to a new run of 1 (the opposite bar is a new crossing).
4. The strategy is valid for entry once the counter reaches **2** and stays valid while the run continues. Entry eligibility therefore begins at the second bar's availability instant. The engine then creates the opportunity at that instant, so the **contract is selected at the eligibility timestamp** with the existing rules (premium band, fresh quote, ranking by distance to band midpoint then spread) and neither the crossing-time contract nor the crossing-time quote is used.
5. Confirmation governs **entry only**. The exit driver keeps reading the unconfirmed raw state: the existing strictly-opposite crossing exit (and TEST-ONLY session liquidation) is unchanged, so an opposite crossing exits a position even if that opposite state would never itself have been confirmed.
6. The engine's opportunity/episode rules are unchanged: a new valid episode is needed for a new opportunity, `CapacityBlockedPolicy.Wait`, one position per variant. A confirmed state that remains confirmed does not create repeated entries. Every other setting (entry window, premium band, 650 units, latency, quote ages, level-1 liquidity, TEST-ONLY brokerage ₹20/order, TEST-ONLY liquidation 15:05, PROVISIONAL costs) is identical.
7. No Core engine change: the confirmation is a research-strategy detail (`ResearchSignalStrategy.ConfirmedRun`, `ResearchVariant.Persistence`).

## 3. Identical input

Both variants run **together as independent books in one replay of each session** (`SessionRunner`, mode `persistence`, `scripts/persistence-run.ps1`): same ticks, same bars, same quotes, same execution configuration. The earlier baseline artifacts are *not* reused for the comparison. Compatibility check of the new baseline against the earlier run: the baseline's per-session trade count, gross and net are compared with the standalone result of the same variant and any difference is reported (the baseline book is independent of other books, so equality is expected; the unit test `TheBaselineBookInThePair_IsIdenticalToTheSameVariantInTheFrozenMatrix` shows the book is identical when the other 31 variants are removed on the synthetic session).

## 4. Quantities to report (all from the new paired runs)

1. Per session and expiry / non-expiry: gross and net P&L, maximum drawdown (closed-trade cumulative net, pooled in time order), quantity-normalised results (per-unit net, net per 650 units, and sums over filled units), for both variants.
2. Opportunities, entry attempts, trades, partial fills, costs, holding times.
3. **Matched signal episodes** (an episode is a maximal run of consecutive bars in the same Positive/Negative state, over all bars from the signal start; baseline episodes are those of the unchanged state machine): *entered by both*, *baseline only* and *delayed only*, each with reasons (for baseline-only: episode shorter than 2 bars / reset before confirmation / not ready on the second bar / ended before the delayed ask qualified / no quote or ask outside the band at eligibility / capacity; for delayed-only: baseline did not enter although the same episode existed, e.g. capacity or ask band at the crossing quote).
4. For matched entries: entry delay in seconds and in bars; **entry price difference only where the contract (token) is identical**, contract changes (token differs) counted and reported separately with their own price/outcome summary.
5. Robustness: net of N=2 and of N=1 without the best session and without the best trade.
6. **Fully-filled-only** results (trades filled at the full 650 units) as a selected diagnostic: selection uses the realised fill, which is known only after the entry, so this is **not an executable improvement** and is labelled so.
7. Survival-curve denominators, restated explicitly (see section 5).

## 5. Survival-curve denominators (clarification of `PERSISTENCE_DIAGNOSTIC.md`)

"Reached k bars" counts every episode (traded or not) that lasted at least k completed bars, pooled over the 17 sessions; an episode cut by the end of data or by readiness loss counts as ending. P(continues at k) is episodes lasting ≥ k+1 divided by episodes lasting ≥ k, so each step has a different denominator, and later steps (k ≥ 3) rest on few episodes and are noisy. The probabilities describe the 17 Development sessions, in which the baseline's 259 episodes include episodes that never produced a trade. They are not forecasts, and a conditional continuation rate of 84 % at k = 1 does not by itself imply an executable improvement: waiting one bar also gives up the part of the move that happens during that bar and changes the contract and quote at entry.

## 6. What would count as informative (decided now, not after the results)

The result is informative only as a descriptive comparison. N=2 is not accepted as an edge on these data regardless of sign; at most, a positive N=2 that also survives removing its best session and best trade, and is not driven by one regime, motivates a **separately pre-registered** test on new data. A negative or null result is reported the same way. No further N, filter or parameter is tried in response to the results.
