# Metric dictionary: production five-level metrics

Versions `futures-depth5-v2` and `options-depth5-v2` (event-based). "5" means five price levels, never five bars. Source: `NiftySignal.AdaptiveObserver` (`Depth5Book`, `Depth5Channel`, `Depth5Metrics`, `FuturesDepth5`, `OptionsDepth5`) and `NiftySignal.MarketSummary/DepthSummary.cs`.

## Book and events

| Term | Definition |
|---|---|
| Level empty | price not positive and finite, or quantity not positive |
| Valid book | best bid and ask present, not crossed, no hole, prices strictly monotone |
| Snapshot event | first book, or any change at levels 2-5, versus the token's previous row |
| Level-1-superseded marker | level 1 changed while levels 2-5 did not: held book unavailable until the next snapshot |
| No-depth event | depth disappeared |
| Availability time | later of exchange time and receipt time |
| Bar | (start, end] of the Fixed13650 futures bar |

## Stored per bar and instrument

| Column | Meaning |
|---|---|
| `Ofi5`, `GrossOfi5` | sum, and sum of absolute values, of price-aligned five-level order-flow contributions between consecutive valid distinct books at most 5 s apart; null when no transition |
| `Ofi5Transitions` (`Direct`, `Bridged`), `Ofi5BridgedNet`, `Ofi5BridgedGapSeconds`, `Ofi5BaselineResets` | transition evidence; bridged means across a superseded marker |
| `BidNotionalEventSum`, `AskNotionalEventSum`, `ValidDepthEvents` | sums of price x quantity over five levels, one per eligible snapshot, and their count |
| `MicroDev5EventSum`, `Tob5EventSum`, `ValidMicroDev5Events` | sums of half spread x (Qb - Qa)/(Qb + Qa) and of (Qb - Qa)/(Qb + Qa), and the count |
| `SnapshotEvents`, `SupersededMarkers`, `InvalidSnapshots`, `RepeatSnapshotsIgnored`, `NoDepthEvents`, `FeedGapEvents` | evidence counters; `FeedGapEvents` has no producer |
| `Depth5*Seconds` | time diagnostics, not used in any v2 value |
| `*TimeWeighted` | v1 columns, null in v2 |

## Values

| Metric | One instrument over a window | Unavailable when | Total Options (CE and PE pooled separately) |
|---|---|---|---|
| Depth L5 | (ΣBid - ΣAsk) / (ΣBid + ΣAsk) | no eligible event | CE value - PE value; contract needs an eligible event in every required bar |
| MicroDev5 | ΣMicroDev5 / events (price units); ratio = mean TOB5 x 100 | no eligible event | CE raw - PE raw, not inverted; same every-bar rule |
| OFI5 | net / gross | no transition (gross null) | (CE net - PE net) / (CE gross + PE gross); contract needs a row in every bar |

A genuine zero is a non-null value with a positive count. Unavailable is null with count 0.

## Windows

Production: 5, 10, 50, 100 bars and Day. Research only: 1 and 3 bars. Basket: five listed strikes around the end bar's close ATM, CE and PE (Lower / Upper shift one strike).

## Columns of the derived files

- `rolling_values.csv`: `depthL5`, `ofi5`, `microdev5` are the calculator's **raw** values. For futures `ofi5` is the **net** sum (divide by gross for the ratio); for Total grids `ofi5` and `depthL5` are as the calculator returns them (`ofi5` raw = CE net - PE net), `ce_contracts` / `pe_contracts` count Depth L5 contracts. `naive_mean_depthL5` is a deliberately wrong average of per-bar ratios, kept only to show the difference.
- `bar_quality.csv`: one row per bar and instrument with the stored counters, value class, and the age of the last valid snapshot at bar close (replayed).
