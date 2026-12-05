# Standalone metrics: results of the frozen matrix (Development data)

**Status: CLOSED (see `PERSISTENCE_DIAGNOSTIC.md` for the one bounded follow-up diagnostic).**
Commit `0bcb84a` (run), branch `research-standalone-metrics`. Rules: `STANDALONE_METRICS_PREREGISTRATION.md` (frozen before any session was run, unchanged). Evidence copies: `docs/evidence/research-standalone/` (`research-results.md` is the complete per-variant report, `research-per-session.csv` the per-session x per-variant table, `research-aggregate.json`, `coverage-table.md`, `pilots.txt`, `exclusions.txt`, `verify-*.txt`); raw per-session JSON and per-bar metric CSVs stay local in `artifacts/research/` (several MB each). **All 18 sessions are Development data; nothing here is validation.**

## 1. What was run

- 17 sessions (2026-09-08 … 2026-10-01), 32 variants each, 13,384 closed trades in total, 0 unresolved positions, 0 zero-trade variant-sessions, 0 quarantined rows. **Coverage exclusion: 2026-09-04 only** (opening coverage 5 of 15 minutes). Four expiry days (09-08, 09-15, 09-22, 09-29), thirteen non-expiry.
- Note on 2026-09-08 (expiry day): the directional residual and relative ratio exist on 103 and 71 of its 113 post-09:30 ready bars (the relative ratio has a long gap), so those variants had fewer chances that day.
- Configuration as pre-registered: immediate entry, entries [09:30, 15:00) IST, ask ₹100–150 on a fresh quote, 650 units validated against lot size 65, one position per variant, no SL / TP1 / final TP, exit on the strictly opposite crossing or session liquidation (**TEST-ONLY liquidation start 15:05**, flat target 15:10), costs from the PROVISIONAL schedule (STT 0.15 % of sell premium, exchange, SEBI, stamp, GST) plus **TEST-ONLY flat ₹20 per order**; both "net" and "net excluding the provisional components" are reported.

## 2. Correctness separated from the findings

| | Status |
|---|---|
| **Code validation** | full unit-test suite 1,900/1,900 passing (33 research tests: signal state machine, causality property, independent metric recomputation, end-to-end frozen matrix on a synthetic session, straddle study, verifier with a corrupted-quote negative test, source-level harness wiring) |
| **Timestamp causality** (what was checked: the order of recorded times only) | Causal chain recorded for every trade: **13,384 entries and 13,038 signal exits traced, 0 violations** (signal bar available ≤ opportunity ≤ intent; intent quote available ≤ intent; fill strictly after the intent and after the signal bar; every exit fill at/after its first attempt and after the signal bar), re-derived independently from the raw timestamps for the pilots. This shows that no decision used information from a later instant. It says **nothing** about whether the fills are realistic. |
| **Execution realism** (NOT established) | The fills come from a simulator: level-1 displayed size only (51.8 % of entries filled partially), placeholder latency of 1 s, placeholder quote freshness of 2 s and entry lifetime, fills at the displayed bid/ask, no queue position, market impact or rejections, historical quotes that do not measure a broker's behaviour, a TEST-ONLY brokerage and liquidation start, and a PROVISIONAL cost schedule. Whether a real order would have filled at these prices, sizes and times is unknown. |
| **Reproducibility / data correctness** | The run is deterministic for a given commit and input (tests; builds are not byte-reproducible, so identity is commit plus clean tree). Independent recomputation from raw rows for both pilots: 72 values per session (futures OHLC and rolling return, 09:30 anchor mids and IVs, CE/PE/directional/straddle residual %), **all matched** (differences 0 to 1e-9). **Not verified by anyone:** the strict buy/sell flow classification behind the futures strict ratio and the relative CE–PE ratio; and bars outside the six sampled per pilot. The other 15 sessions were not independently re-verified. |
| **Evidence of an edge** | **None.** See section 4. |

## 3. Results

Totals over all 32 variants: gross ₹-2.54 M, costs ₹2.44 M (₹182 per closed trade), net ₹-4.98 M. **27 of 32 variants have negative net after costs; only 5 are positive** (4 continuation, 1 reversal). Excluding the provisional cost components 5 of 32 are positive. Net was negative on both expiry days (₹-0.87 M over 4 sessions) and non-expiry days (₹-4.11 M over 13) when all variants are summed. The best variant is positive in at most 9 of 17 sessions; the median variant is positive in 7 of 17.

Variants with positive net (the complete table of all 32 is in the evidence report):

| Variant | Closed | Net ₹ | Expectancy ₹ | Win | Net w/o best session | Net w/o best trade | Expiry / non-expiry net ₹ | Sessions positive |
|---|---|---|---|---|---|---|---|---|
| relstrict.prev15.cont | 272 | +87,932 | 323 | 37 % | **-8,385** | +25,449 | -10,302 / +98,234 | 9/17 |
| futstrict.prev15.cont | 222 | +66,783 | 301 | 38 % | +3,246 | +23,230 | -32,466 / +99,249 | 9/17 |
| futret.prev10.cont | 397 | +63,568 | 160 | 35 % | **-32,316** | +1,744 | +91,746 / -28,178 | 8/17 |
| futret.prev15.cont | 316 | +36,734 | 116 | 36 % | **-62,379** | **-20,295** | -50,237 / +86,971 | 8/17 |
| futstrict.sinceopen.rev | 204 | +14,779 | 72 | 49 % | **-35,624** | **-21,787** | +94,595 / -79,815 | 9/17 |

**Pre-registered triage** (≥100 closed trades; net > 0; net > 0 without the best session and without the best trade; Prev10/Prev15 siblings agree in sign; expiry and non-expiry do not disagree in sign with ≥ 30 trades each): **0 of 32 variants pass.** Every positive variant fails at least two rules, and for all five the sibling check or the regime check or the best-session check fails. `futstrict.prev15.cont` comes closest (it survives removing its best session by ₹3.2 k) but its Prev10 sibling is negative (₹-20.6 k) and it loses ₹32 k on expiry days against +₹99 k otherwise.

Other required figures: median trades per session ranges 9–50; 22 of 32 variants exceed 15 per session (10 are within 5–15; reported, not tuned); mean holding 342–1,683 s; mean bid-based MFE ₹4.85–15.21 and MAE ₹-12.82 to ₹-5.26 per unit; win rate 31–45 % for continuation and 43–57 % for reversal (low win rates with some large winners and a high cost per trade); 51.8 % of entries were partial fills (level-1 displayed size), so rupee results mix position sizes. Pilot-session positivity did **not** carry over: in the two pilots 12 of 16 continuation variants were positive; across 17 sessions it is 4 of 16.

## 4. What the evidence supports, and what it does not

**Supports (descriptively, on Development data):**
- The machinery is causal and reproducible, and the exported metric values equal an independent computation from raw rows at the sampled bars.
- At the frozen settings, trading each of these four metrics standalone with immediate entry and an opposite-crossing exit **loses money after costs in 27 of 32 variants**. **Gross P&L was already negative before any charges in 24 of 32 variants**; the charges (₹182 per closed trade, 418 closed trades per variant on average across the 17 sessions) then add ₹2.44 M of cost. **How the loss divides between signal direction, simulated spread and fill assumptions, and charges is unresolved**; this analysis does not attribute it, and no statement is made that costs or friction dominate directional content.
- Continuation beat reversal in gross terms in 14 of 16 pairs (post-hoc descriptive from the reported gross), i.e. the sign hypothesis "positive means bullish" is weakly favoured over its opposite. That is a direction-consistency observation only; both sides lose on average, so it is not a profitable rule.

**Does not support:**
- Any claim of an edge, of positive expectancy net of costs, or of a ranking among the 32 variants: no variant meets the triage rules; the five positive variants each depend on one session or one trade, change sign between expiry and non-expiry days or between their 10- and 15-bar siblings, and are the best of 32 trials, so some positivity is expected by chance.
- Any statement about the strict-flow metrics' classification, other days, other windows or other costs/brokerage (the brokerage and the liquidation start are TEST-ONLY placeholders; the cost schedule is provisional).

## 5. Straddle residual (descriptive, never traded)

Pooled over 17 sessions (details in the evidence report): after the straddle residual is above its reference the mean absolute 30-minute futures move is slightly larger than after it is below (since-09:30: 13.1 vs 11.1 bps; previous-10: 12.5 vs 11.6; zero: 12.5 vs 10.9; baseline "Any" 12.0 / 12.0 / 11.8), with overlapping bars (N ≈ 900–1,200 per cell, far fewer independent observations). At crossings only (N ≈ 45–220 per cell) the difference is 12.5 vs 11.6 bps at previous-10 and 12.8 vs 10.7 at since-09:30, i.e. small, with no noise test run, and the forward change of the residual itself is mechanically larger when it starts farther from its reference. No direction is implied and nothing is concluded; the study is a candidate input for a later gated experiment, not a result.

## 6. Re-centre diagnostic for the relative CE–PE ratio

53–93 % of the ratio's crossings (32.5 % for the zero reference) were flagged as affected by a band re-centre (the band re-centres on ~11–15 % of post-09:30 bars). The frozen rule was not changed. The affected/unaffected split of closed trades is in the evidence report; the unaffected groups are small, so the split cannot tell whether re-centres matter.

## 7. Next bounded research step (not started)

Do not optimise these 32 variants. At the frozen settings 24 of 32 variants were already negative before charges, 27 of 32 are negative after them, and trade frequency (median 9–50 per session) is above the intended band; why is not attributed. **The experiment is closed.** The only follow-up examined so far is the bounded persistence diagnostic on one variant, `PERSISTENCE_DIAGNOSTIC.md`, which proposes one small exploratory experiment (not run). The relative CE–PE flow metric and the straddle residual are kept as separate studies and are not part of it.

Any follow-up must be a new, named experiment with its own pre-registration; the 17 sessions here are Development data and cannot validate it.
