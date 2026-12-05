# N=2 persistence experiment: results (EXPLORATORY, data-dependent; Development data)

Pre-registration: `PERSISTENCE_N2_PREREGISTRATION.md` (committed before any session was run, commit `6b4d68e`; run on that commit with a clean tree, in the owner's terminal). Complete generated tables: `PERSISTENCE_N2_RESULTS_TABLES.md`; evidence CSVs (trades, episodes, matched pairs, baseline compatibility): `docs/evidence/research-persistence-n2/`. The 17 sessions remain Development data. The variant, the metric and N=2 were chosen after seeing these same sessions, so nothing here can validate anything. One comparison only (N=2 vs N=1); no sweep, no other filter.

## 1. Integrity of the comparison

- N=1 and N=2 ran together as independent books in one replay of each of the 17 sessions (same ticks, bars, quotes, execution configuration).
- **Baseline compatibility demonstrated:** the N=1 book of the new runs equals the earlier full-matrix run of the same variant in all 17 sessions (closed trades, gross and net identical). The earlier 222-trade baseline is therefore the same object.
- Both variants recorded the same 259 crossings in every session, equal to the states reconstructed from the exported metric values.
- N=2 mechanics, checked on all 184 N=2 trades: 0 entries decided on a crossing bar, 0 fills before the eligibility instant, 0 first entries whose signal bar differs from the second consecutive ready bar; every trade maps to an episode with a consistent side. The existing opposite-crossing exit was untouched.

## 2. Headline (all 17 sessions)

| | N=1 (baseline) | N=2 |
|---|---|---|
| Trades | 222 | 184 (10.8 per session on average; baseline 13.1) |
| Gross Rs | +105,827 | **-54,564** |
| Costs Rs | 39,044 | 34,264 |
| Net Rs | **+66,783** | **-88,828** |
| Net per unit filled Rs | +0.70 | -1.02 |
| Net per 650 units Rs | +457 | -663 |
| Max drawdown (closed, pooled) Rs | 138,024 | 166,018 |
| Sessions positive | 9 of 17 | 7 of 17 |
| Win rate | 38 % | 42 % |
| Partial entries | 127 (57 %) | 94 (51 %) |
| Net without best session / best trade Rs | +3,246 / +23,230 | **-148,023 / -133,193** |
| Opportunities / attempts | 223 / 278 | 184 / 217 |
| Mean holding time s | 1,392 | 1,504 |

Expiry days (4 sessions): N=1 net -32,466 (54 trades), N=2 -127,820 (46). Non-expiry (13): N=1 +99,249 (168), N=2 +38,992 (138); per unit +1.35 vs +0.60. Per-session rows are in the tables file; N=2 net was higher than N=1 in 5 sessions (09-08, 09-09, 09-16, 09-23, 09-28) and lower in 12; the largest drops were 09-29 (-80.5 k), 10-01 (-38.9 k), 09-22 (-18.9 k), 09-18 (-17.7 k) and 09-24 (-18.4 k). N=2 is negative after removing its best session and its best trade (the baseline was barely positive after removing its best session, +3,246).

## 3. Where the difference comes from (matched signal episodes)

259 episodes; 217 lasted two or more bars (the N=2 eligible set). N=2 never entered an episode the baseline did not (delayed-only: 0).

| Episodes | Count | N=1 trades, net Rs | N=2 trades, net Rs |
|---|---|---|---|
| Entered by both | 184 | 184, +106,996 | 184, **-88,828** |
| Baseline only (N=2 did not enter) | 38 | 38, **-40,214** | 0 |
| Neither | 37 | 0 | 0 |

Baseline-only reasons: 36 episodes lasted a single bar, so confirmation never happened (their N=1 trades lost 37,949 in total); 2 were confirmed only after the 15:00 entry-window close (-2,265). The neither group is 6 short/unready episodes and 31 with no qualifying ask or capacity in either variant (inferred from timing, not a recorded per-opportunity rejection).

So the filter did what the diagnostic expected on the trades it removed: dropping the 38 baseline-only entries is worth +40,214. But the 184 entries both variants kept moved from +106,996 to -88,828, a swing of -195,824 that is larger than the gain, hence the net change of -155,611.

**Entry delay** (N=2 fill minus N=1 fill, matched pairs): median 109 s, p90 378 s, max 675 s; always one bar (signal bar difference = 1 in every pair). The minimum was -4.6 s (one pair filled earlier under N=2; the reason, probably a later qualifying quote for the baseline, was not examined).

**Identical contract (155 pairs):** the entry price difference was negligible: mean +0.05 Rs per unit (median +0.10; N=2 higher in 80, lower in 70, equal in 5). The size-weighted result per unit: N=1 -0.69, N=2 -2.51 pooled; but the mean of the paired per-unit differences is only -0.02 (N=2 better per unit in 69 of 155). Filled quantity matched in only 50 of the 155 pairs (partial fills are drawn separately in each book), so the rupee gap here (-46,959 vs -187,618) is largely size luck rather than an entry-price effect. Read as: waiting one bar did not systematically worsen the entry price on the same contract.

**Contract changed (29 pairs):** the later eligibility chose a different contract (cheaper ask on average: 122.24 vs 127.63). These 29 carried the baseline's best trades: N=1 net +153,955, N=2 +98,790; per unit 12.34 vs 8.04 pooled, N=2 better in 10 of 29. Entry prices are not compared across contracts.

**Fully-filled-only (a selected diagnostic: selection uses the realised fill, known only after the order, so it is not an executable improvement):** N=1 95 full fills +76,827 (+1.24 per unit); N=2 90 full fills -92,042 (-1.57 per unit). Partial fills: N=1 127 trades -10,045; N=2 94 trades +3,214. Matched pairs where both entries filled fully: 50, net +105,105 (N=1) vs +68,469 (N=2). The direction of the result does not depend on the fill size.

## 4. Survival-curve denominators

Each row has its own denominator: the "reached k" count is every episode of the 17 sessions (traded or not, censored episodes counted as ending) that completed at least k bars; P(continues) = lasted ≥ k+1 over reached k. Reached 259, 217, 200, 185, 172, 161, 155, 146, 138, 131 for k = 1…10, giving 84 %, 92 %, 93 %, 93 %, 94 %, 96 %, 94 %, 95 %, 95 %, 91 %. Later rows rest on fewer episodes. The 84 % conditional continuation at k = 1 is a statement about episodes, not a result for a trading rule: the results above show that the rule built on it did not improve the net outcome.

## 5. What this supports and does not support

**Supports (descriptively, on these Development sessions):**
- Requiring one confirming bar removes entries that were short-lived, and those lost money (38 entries, -40,214), as the diagnostic suggested.
- It does not produce a better strategy: net, gross, drawdown, best-session/best-trade robustness and sessions-positive all moved the wrong way, and the baseline's positive total largely came from the entries that N=2 keeps but takes a bar later or on a different contract.
- On identical contracts the one-bar delay is roughly neutral per unit (-0.02 mean paired difference); the rupee differences are dominated by fill-size differences and by the 29 contract changes, which are also where the baseline's best trades sit.

**Does not support:** any claim of an edge for either variant; any claim that N=2 is better or that larger N would be better (not tested, no sweep is planned); any statement that the simulated fills, latency or costs reflect a broker (unchanged TEST-ONLY / PROVISIONAL placeholders). The result is itself data-dependent: with 17 sessions, 222 vs 184 trades, a handful of sessions decide the sign.

## 6. Status

The experiment is closed and stopped here: no further N, filters, metric combinations, persistence infrastructure, deployment or broker orders. CP6.2 remains paused; the relative CE–PE flow and straddle studies are untouched. Any follow-up must be a new named, pre-registered experiment.
