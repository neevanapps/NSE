# Persistence diagnostic: `futstrict.prev15.cont` (futures strict ratio, previous-15 reference, continuation)

Follow-up to `STANDALONE_METRICS_RESULTS.md`, bounded: **existing artifacts only, no new simulation, no new infrastructure.** Development data (all 18 sessions); descriptive; nothing here selects or validates a rule. The relative CE-PE flow metric and the straddle residual are **not** part of this study. CP6.2 remains paused. Amounts are rupees (Rs) for the filled quantity.

## Findings in short

1. **Per session:** 9 of 17 sessions are positive (best Rs +63,536, worst Rs -68,960). Non-expiry days: 168 trades, net Rs +99,249. Expiry days: 54 trades, net Rs -32,466. Gross before charges: Rs +105,827; charges Rs 39,044; net Rs +66,783 (reconciles exactly with the aggregate report; drawdown Rs 138,024, also exact).
2. **How long states last** (259 episodes, 128 Positive and 131 Negative): median 10 completed bars (852 s), p25 3 bars (242 s), p75 15 bars (1,790 s), p90 19 bars, max 36 bars (7,839 s). 16 % of episodes last one bar, 23 % two bars or fewer; 18 % last 17 bars or more. The median episode length differs a lot between sessions (3 to 16 bars); busy sessions (09-23, 09-24) have short episodes.
3. **Brief crossings do not account for most of the loss.** Trades whose episode lasted 1-2 bars: 49 trades, net Rs -50,087 (12 % of the loss magnitude among losing trades). 3-8 bars: 48 trades, net Rs -128,182, of which the 5-8 bar group alone is Rs -103,990 with a 9 % win rate (23 trades over 13 sessions, but four full-size 650-unit trades account for about Rs 52 k of it). **Sustained states (9+ bars) also lose often**: 62 of their 125 trades are losers totalling Rs -357,026, i.e. 62 % of all loss magnitude; they are outweighed by 63 winners totalling Rs +602,077, giving a net of Rs +245,051. So the money is made in the long states and lost in a spread of shorter ones and in sustained-state losers; no single type of crossing explains the losses.
4. **Observable versus eventual persistence.** Under the frozen rule the strategy enters immediately: 216 of 222 entries are filled when the state has completed only one bar (median 3 s, p90 8 s after the crossing bar), so almost no persistence is observable at entry and the artifacts cannot show what a later entry would have earned. The eventual duration is known only afterwards; the groupings by eventual duration above and below are labels for describing where the result came from and **must not be used as an entry filter**. What is observable is the survival curve of the signal itself: once one bar has completed, 84 % of the states continue one more bar; after two bars 92 %, and for bars 3-10 between 91 % and 96 % per bar.
5. **Trade detail** (table 3c): mean charges per trade are Rs 155-197 at every duration; 50-69 % of entries are partial fills (the shorter groups slightly more); mean hold grows from 118 s (1-bar episodes) to 2,889 s (17+ bars). Per unit filled (which removes the partial-fill mix): 1-4 bars about -Rs 2.1 to -2.8 net, 5-8 bars -Rs 11.6, 9-16 bars +Rs 3.2, 17+ bars +Rs 6.3.
6. **Reconciliation:** 223 opportunities, 278 entry attempts, 222 positions opened and closed, 0 unresolved; 127 partial entries (57.2 %) and 95 full ones; exit fills: 322 signal-exit fills (208 positions closed by the signal) and 26 liquidation fills (14 positions closed by liquidation only); blocked by capacity 725 times, ask above the limit 431. The reconstructed state sequence reproduces all 259 recorded crossings in all 17 sessions, every trade maps to an episode of its own side. Side split (descriptive): PE trades Rs +93,033, CE trades Rs -26,251.

**Limits.** 222 trades, 259 episodes, 17 sessions, 4 expiry days; groups by eventual duration are small (13-81 trades) and ex post; partial fills confound rupee comparisons (hence the per-unit view); no significance test was run; and the long-duration profits could simply reflect trending days. This diagnostic does not show that persistence causes better results.

## Proposed exploratory experiment (NOT run, not pre-registered yet)

**Name:** `futstrict.prev15.cont.p2` - one variant, exploratory. Everything is identical to `futstrict.prev15.cont` (same metric, Prev15 reference, continuation, immediate entry once allowed, 650 units, ask band, no SL/TP, exit on the strictly opposite state) **except that an entry is allowed only after the state has held for N = 2 consecutive completed bars** (the crossing bar and the next); an interruption by Undefined/Neutral resets the count; the exit rule is unchanged.

**Why N = 2, without looking at P&L:** the signal's own survival curve above is the only input: the large drop in continuation probability is at the first completed bar (84 %), after which it is stable (91-96 % per bar). N = 2 is the smallest requirement that passes that step. N = 1 is the baseline already measured. **No other N is tested, no sweep, no tuning.** (Disclosure: N was informed by the persistence statistics of these same 17 sessions, which is mild data dependence.)

**Questions it answers (descriptive, paired with the existing N = 1 run on the same sessions):** (a) how many opportunities and trades disappear (about 16 % of episodes last one bar); (b) the change in entry price versus N = 1 for the same episode; (c) the change in net and gross per unit filled, charges per trade, the partial-fill share, the share of loss in brief versus sustained trades, and the maximum drawdown; (d) per session and expiry versus non-expiry. A "fully filled entries only" view (650 units) is reported as a sensitivity. **No P&L threshold defines success**; any favourable result stays exploratory and would need forward sessions that have not been examined.

**Cost to run:** a small addition to the research strategy (a consecutive-bar counter), one variant, the existing runner (about 7 minutes per session; roughly 40 minutes for 17 sessions at 3 in parallel), no engine change, no infrastructure. It needs its own pre-registration addendum that fixes: the exact count rule above, the pairing by episode, and the list of reported quantities.

# Tables (generated from the artifacts by a script; commit `0bcb84a` data)

**Definitions.** An *episode* is a maximal run of consecutive completed bars in the same Positive or Negative state (Positive asks for CE, Negative for PE under continuation). *Eventual duration* (bars and seconds from the end of the first bar to the end of the first bar that is no longer in the state) is **only known after the episode ends and must never be used as an entry filter**. *Persistence at entry* = completed bars of the episode whose end is at or before the entry fill time; this IS observable when deciding. Episodes cut off by the end of the data are marked censored.

## 1. Per session and expiry / non-expiry

| Session | Expiry | Crossings | Episodes | Median episode bars | Median episode s | Opportunities | Attempts | Opened | Partial entries | Gross Rs  | Costs Rs  | Net Rs  | Mean hold s | Units filled |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 2026-09-08 | yes | 10 | 10 | 10 | 1960 | 9 | 11 | 8 | 6 | -14,017 | 1,215 | -15,232 | 2290 | 2795 |
| 2026-09-09 | no | 11 | 11 | 9 | 863 | 5 | 6 | 5 | 4 | 19,897 | 680 | 19,216 | 3710 | 1365 |
| 2026-09-10 | no | 8 | 8 | 12 | 1860 | 4 | 4 | 4 | 1 | -5,935 | 817 | -6,751 | 4370 | 2145 |
| 2026-09-11 | no | 11 | 11 | 11 | 1035 | 11 | 17 | 11 | 6 | 34,314 | 1,947 | 32,367 | 1664 | 4680 |
| 2026-09-15 | yes | 17 | 17 | 7 | 306 | 13 | 16 | 13 | 10 | -67,210 | 1,750 | -68,960 | 1407 | 4160 |
| 2026-09-16 | no | 8 | 8 | 11 | 3337 | 8 | 9 | 8 | 5 | -39,601 | 1,493 | -41,094 | 2385 | 3965 |
| 2026-09-17 | no | 9 | 9 | 11 | 1436 | 8 | 9 | 8 | 3 | 65,280 | 1,743 | 63,536 | 2344 | 4095 |
| 2026-09-18 | no | 11 | 11 | 4 | 1097 | 11 | 15 | 11 | 6 | -13,839 | 1,915 | -15,754 | 1390 | 4680 |
| 2026-09-21 | no | 7 | 7 | 15 | 2744 | 5 | 5 | 5 | 2 | 6,884 | 955 | 5,928 | 3347 | 2405 |
| 2026-09-22 | yes | 15 | 15 | 12 | 1665 | 14 | 17 | 14 | 7 | 37,648 | 2,529 | 35,119 | 1313 | 5915 |
| 2026-09-23 | no | 22 | 22 | 3 | 506 | 20 | 20 | 20 | 11 | -34,681 | 3,418 | -38,099 | 869 | 8385 |
| 2026-09-24 | no | 28 | 28 | 4 | 348 | 26 | 38 | 26 | 17 | -5,567 | 4,261 | -9,828 | 721 | 10335 |
| 2026-09-25 | no | 26 | 26 | 12 | 664 | 25 | 34 | 25 | 13 | 46,673 | 4,835 | 41,838 | 764 | 12155 |
| 2026-09-28 | no | 18 | 18 | 9 | 1195 | 15 | 17 | 15 | 6 | -19,191 | 2,819 | -22,010 | 1264 | 6890 |
| 2026-09-29 | yes | 24 | 24 | 8 | 468 | 19 | 26 | 19 | 12 | 20,075 | 3,468 | 16,607 | 1008 | 8515 |
| 2026-09-30 | no | 10 | 10 | 16 | 1464 | 9 | 9 | 9 | 6 | 51,451 | 1,544 | 49,907 | 2040 | 3380 |
| 2026-10-01 | no | 24 | 24 | 10 | 734 | 21 | 25 | 21 | 12 | 23,647 | 3,654 | 19,993 | 860 | 9035 |
| **Expiry days (4)** | | 66 | 66 | | | 55 | 70 | 54 | 35 | -23,504 | 8,962 | -32,466 | | 21385 |
| **Non-expiry days (13)** | | 193 | 193 | | | 168 | 208 | 168 | 92 | 129,331 | 30,082 | 99,249 | | 73515 |

Sessions with positive net: 9 of 17. Best session net Rs 63,536, worst Rs -68,960.

## 2. How long the states last (all 17 sessions, every episode, traded or not)

Episodes: 259 (128 Positive, 131 Negative; 17 censored by the end of the data). Completed bars: min 1, p25 3, median 10, p75 15, p90 19, max 36. Elapsed seconds: min 0, p25 242, median 852, p75 1790, p90 3403, max 7839.

| Eventual duration (bars) | Episodes | Share |
|---|---|---|
| 1 | 42 | 16% |
| 2 | 17 | 7% |
| 3-4 | 28 | 11% |
| 5-8 | 34 | 13% |
| 9-16 | 92 | 36% |
| 17+ | 46 | 18% |

Observable survival (uses only information available once k bars have completed): among episodes that reached k completed bars, the share that lasted at least one more bar. (Censored episodes are counted as ending.)

| Reached k bars | Episodes | Lasted >= k+1 | P(continues) |
|---|---|---|---|
| 1 | 259 | 217 | 84% |
| 2 | 217 | 200 | 92% |
| 3 | 200 | 185 | 93% |
| 4 | 185 | 172 | 93% |
| 5 | 172 | 160 | 93% |
| 6 | 160 | 154 | 96% |
| 7 | 154 | 145 | 94% |
| 8 | 145 | 138 | 95% |
| 9 | 138 | 131 | 95% |
| 10 | 131 | 119 | 91% |

## 3. Trades against signal persistence

Trades: 222; mapped to an episode: 222; not mapped: 0; trade side inconsistent with its episode's state: 0.

### 3a. By EVENTUAL episode duration (ex post, known only afterwards: describes where the money was lost, not a usable filter)

| Group | Trades | Net Rs  | Gross Rs  | Costs Rs  | Expectancy Rs  | Win | Mean hold s | Mean qty | Partial entries |
|---|---|---|---|---|---|---|---|---|---|
| 1 bars | 36 | -37,949 | -32,240 | 5,709 | -1,054 | 31% | 118 | 377 | 58% |
| 2 bars | 13 | -12,138 | -10,056 | 2,082 | -934 | 31% | 348 | 385 | 69% |
| 3-4 bars | 25 | -24,192 | -19,666 | 4,526 | -968 | 20% | 438 | 458 | 60% |
| 5-8 bars | 23 | -103,990 | -100,432 | 3,558 | -4,521 | 9% | 780 | 390 | 61% |
| 9-16 bars | 81 | 111,682 | 126,168 | 14,486 | 1,379 | 44% | 1780 | 429 | 57% |
| 17+ bars | 44 | 133,369 | 142,051 | 8,682 | 3,031 | 61% | 2889 | 480 | 50% |
| all | 222 | 66,783 | 105,827 | 39,044 | 301 | 38% | 1392 | 427 | 57% |

Brief episodes (1-2 bars): 49 trades, net Rs -50,087; medium (3-8): 48 trades, net Rs -128,182; sustained (9+): 125 trades, net Rs 245,051. Total Rs 66,783.

### 3b. By persistence AT ENTRY (observable): completed bars of the episode at the entry fill

| Group | Trades | Net Rs  | Gross Rs  | Costs Rs  | Expectancy Rs  | Win | Mean hold s | Mean qty | Partial entries |
|---|---|---|---|---|---|---|---|---|---|
| 1 bar(s) at entry | 216 | 83,996 | 121,943 | 37,948 | 389 | 38% | 1403 | 426 | 57% |
| 2 bar(s) at entry | 4 | -12,900 | -12,223 | 676 | -3,225 | 25% | 847 | 422 | 75% |
| 3-4 bar(s) at entry | 0 | 0 | 0 | 0 | n/a | n/a | n/a | n/a | n/a |
| 5+ bar(s) at entry | 2 | -4,314 | -3,894 | 420 | -2,157 | 50% | 1277 | 552 | 50% |

Seconds from the episode's start to the entry fill: median 3, p75 5, p90 8, max 23. Most entries happen within the crossing bar's own interval, so almost no persistence is observable at entry under the frozen rule (it enters immediately); an existing trade cannot be re-priced for a later entry from these artifacts.

### 3c. Hold time, filled quantity, costs and exit reason by eventual duration

| Eventual duration | Trades | Mean hold s | Median hold s | Mean qty | Partial | Mean costs Rs  | Signal exits | Liquidation |
|---|---|---|---|---|---|---|---|---|
| 1 | 36 | 118 | 96 | 377 | 58% | 159 | 36 | 0 |
| 2 | 13 | 348 | 287 | 385 | 69% | 160 | 13 | 0 |
| 3-4 | 25 | 438 | 314 | 458 | 60% | 181 | 24 | 1 |
| 5-8 | 23 | 780 | 886 | 390 | 61% | 155 | 23 | 0 |
| 9-16 | 81 | 1780 | 1618 | 429 | 57% | 179 | 77 | 4 |
| 17+ | 44 | 2889 | 2295 | 480 | 50% | 197 | 35 | 9 |

Net per UNIT filled (to remove the effect of partial fills):

| Eventual duration | Net Rs  per unit | Gross Rs  per unit |
|---|---|---|
| 1 | -2.79 | -2.37 |
| 2 | -2.43 | -2.01 |
| 3-4 | -2.11 | -1.72 |
| 5-8 | -11.59 | -11.2 |
| 9-16 | 3.21 | 3.63 |
| 17+ | 6.31 | 6.72 |

## 4. Do brief crossings dominate the losses, or do sustained states also lose?

- **1-2 bars**: 49 trades; 34 losers totalling Rs -67,744 (12% of all gross losses of losing trades), 15 winners totalling Rs 17,658; net Rs -50,087.
- **3-8 bars**: 48 trades; 41 losers totalling Rs -154,882 (27% of all gross losses of losing trades), 7 winners totalling Rs 26,700; net Rs -128,182.
- **9+ bars**: 125 trades; 62 losers totalling Rs -357,026 (62% of all gross losses of losing trades), 63 winners totalling Rs 602,077; net Rs 245,051.

## 5. Reconciliation: opportunities, entries, partial fills, exits, P&L, drawdown

- Opportunities 223 -> entry attempts 278 -> positions opened 222 (= closed 222; unresolved 0). Opportunity ends: Cancelled:StrategyInvalidated:SideChanged=1; Consumed:Filled=95; Consumed:PartiallyFilled=127.
- Blocking / rejection reasons (summed): AskAboveLimit=431; Blocked:CapacityBusy=725; NoEligibleContract=1; SessionNotEligible=36.
- Entry sizes: full 650 units in 95 trades; partial in 127 (57.2%); mean filled 427 units; total 94900 units.
- Exit fills by reason: SessionLiquidation=26; StrategyExit=322; positions closed by a signal exit: 208; by liquidation only: 14.
- Trade-level sums: gross Rs 105,827 - costs Rs 39,044 = net Rs 66,783 (difference 0); the aggregate report says gross 105,827, costs 39,044, net 66,783.
- Maximum drawdown of the cumulative closed net in closing order: Rs 138,024 overall (the aggregate report: 138,024); expiry-day trades alone Rs 94,217; non-expiry alone Rs 69,064.

| Group | Trades | Net Rs  | Gross Rs  | Costs Rs  | Expectancy Rs  | Win | Mean hold s | Mean qty | Partial entries |
|---|---|---|---|---|---|---|---|---|---|
| expiry days | 54 | -32,466 | -23,504 | 8,962 | -601 | 33% | 1373 | 396 | 65% |
| non-expiry days | 168 | 99,249 | 129,331 | 30,082 | 591 | 40% | 1398 | 438 | 55% |
| CE | 111 | -26,251 | -6,006 | 20,245 | -236 | 34% | 1377 | 454 | 53% |
| PE | 111 | 93,033 | 111,833 | 18,799 | 838 | 42% | 1406 | 401 | 61% |


