# Dataset v3 metric dictionary (exact calculation semantics)

Dataset v3 is additive to v2: every v2 file and column is unchanged (v2 stays reproducible from the earlier commits, 72615af and d035940), and v3 adds columns and files. Nothing here changes a production formula;
every metric is produced by the production calculators in the replay, or is a plain quotient of two production fields written with its numerator and denominator.
Missing is an empty cell, never zero. No outcomes, weights or thresholds appear anywhere. Synthetic parity tests: `NiftySignal.Tests/Research/{DatasetV3Tests,Depth5ParityTests,RollingWindowParityTests}.cs`.

## Files per session (`days/<date>/`)
| File | Grain | New in v3 | Source |
|---|---|---|---|
| `nifty_<date>_option_contract_bars_long.csv` | bar x recorded contract | six appended columns `os3_delta_start/end/change`, `os3_vega_start/end/change` | engine `OptionStrikeBarMetrics` (option-strike-v3) |
| `nifty_<date>_futures_depth5_bars.csv` | bar | yes | production `FuturesDepth5Tracker` (futures-depth5-v2, event based) |
| `nifty_<date>_options_depth5_bars_long.csv` | bar x universe contract | yes | production `OptionsDepth5Tracker` (options-depth5-v2, event based) |
| `nifty_<date>_rolling_windows_v3.csv` | bar x window (1, 3, 5, 10, 20) | yes | production MarketSummary calculators over renumbered windows |
| `nifty_<date>_session_metadata_v3.json` | session | yes | measured facts, versions, conventions, authorization |

The Top-5 sidecars are replayed from the frozen raw rows with the production feed (`FuturesDepth5Feed`, depth-originated rows only, 5 s freshness), delivered to the engine before each availability group exactly like live and recovery. The core rows are unchanged by it (tested: core packages equal with depth tracking on and off).

## Greeks (the six fields)
`os3_delta_*` = Black-Scholes delta (raw, signed: put delta negative), `os3_vega_*` = vega for a full 1.00 volatility move (not per vol point), at bar start, bar end, and `change = end - start`, from the fresh mid, the band's synthetic underlying, time to expiry and the risk-free rate, with the same solved volatility as `os2_iv_*`.
Empty = no fresh mid or no IV solution at that instant (never zero). Real-session coverage is measured per session in `session_metadata_v3.json` (`rows_with_greek_delta_change`) and is not assumed.

## Per-bar depth5 columns (futures and options)
| Column | Exact semantics |
|---|---|
| `ofi5_net`, `ofi5_gross` | price-aligned five-level OFI summed over the bar's valid transitions; gross = sum of absolute contributions; empty when the bar has no valid transition (a baseline alone is not evidence) |
| `ofi5_ratio` | `ofi5_net / ofi5_gross` (the production ratio x 100 is the same quotient); empty if gross is zero or missing |
| `ofi5_transitions`, `_direct_`, `_bridged_`, `ofi5_bridged_net`, `ofi5_bridged_gap_s`, `ofi5_baseline_resets` | transition counts; bridging only across L1-superseded markers when both endpoints are valid and at most 5 s apart (D10); invalid, no-depth, feed-gap and stale states break the baseline |
| `microdev5_event_sum`, `microdev5_valid_events`, `microdev5_mean` | production MicroDev5Proxy per distinct valid event = `((Ask1-Bid1)/2) x ((Qb-Qa)/(Qb+Qa))` (Qb, Qa = sums of levels 1-5); `mean = sum / events` (price units); raw, positive = bid-heavy; the Dashboard shows it inverted once at render time |
| `tob5_event_sum`, `tob5_mean` | per event `(Qb-Qa)/(Qb+Qa)`; mean = sum / events (the production ratio is mean x 100) |
| `bid_notional_event_sum`, `ask_notional_event_sum`, `depth_valid_events` | per valid event notional `sum(price x qty)` over five bid and five ask levels, summed over the bar's distinct valid events |
| `depth_l5_imbalance_event` | `(sumBid - sumAsk) / (sumBid + sumAsk)` of the pooled event notionals, in [-1, +1]. EVENT based; the time-weighted variants below are legacy and are not used as primary |
| `snapshot_events`, `superseded_markers`, `invalid_snapshots`, `repeat_snapshots_ignored`, `no_depth_events`, `feed_gap_events` | event counts by kind (identical consecutive snapshots are repeats, not transitions) |
| `usable_s`, `stale_s`, `invalid_s`, `superseded_s`, `no_depth_s`, `unobserved_s` | seconds of each book state in the bar (quality only; never a weight in a primary metric) |
| `tw_tob5`, `tw_microdev5`, `tw_depth_imbalance`, `tw_bid_notional`, `tw_ask_notional` | legacy time-weighted values over `usable_s`, exported under separate names for comparison only |

## Rolling windows (1, 3, 5, 10, 20 completed bars)
Production windows are 5, 10, 50, 100 and Day; 1, 3 and 20 are research windows with identical mechanics. For the bar `end` and window N the rows `end-N+1 .. end` are renumbered 1..N and the production calculator's Day row is read; ratios are rebuilt from pooled numerators and denominators by those calculators (normalized percentages are never averaged here).
The 5- and 10-bar rows are tested equal to the production windows computed directly on the full history. Greek changes use the production fixed-window rule on the original numbering: previous = the same contract's value at the end of bar `end-N` (the stored start of bar 1 when the window reaches the first bar); nothing stands in for a missing endpoint.

| Column group | Definition |
|---|---|
| identity | `trade_date`, `bar_seq`, `window_bars`, `start_ist` (start of the window's first bar), `end_ist`, `available_ist` (= bar close availability, the earliest decision time), `window_elapsed_s` (sum of bar durations; windows are bar counts, not durations) |
| eligibility | `window_complete` (N bars exist), `window_all_bars_valid` (production readiness policy), `window_zero_duration_bars`, `window_pre_signal_bars` (bars closing at or before 09:30), `window_max_gap_from_previous_s`, `window_eligible`, `window_ineligible_reason`. An ineligible window keeps its row and its values stay empty; contaminated windows are never bridged or compressed. No gap threshold is chosen; the gap is exported as a number |
| decision-time identity | `expiry` (the band's actual option expiry), `dte_calendar_days`, `band_center_strike` (band chosen at the START of the window's last bar), `basket_ce_tokens`, `basket_pe_tokens` (the ATM +- 2 production Total basket), `basket_problems` |
| futures | `fut_price_dir`, `fut_strict_dir`, `fut_enriched_dir`, `fut_ofi_l1`, `fut_microdev_l1` (level-1 versions), `fut_ofi5`, `fut_microdev5`, `fut_depth_l5` (event based), each as `_raw`, `_num`, `_den` (the production `Metric`: raw value, numerator, denominator; ratio = num/den x 100) |
| futures support | `fut_coverage`, `fut_volume`, `fut_activity_per_s`, `fut_depth_events`, `fut_microdev5_events` |
| options Total basket | `opt_strict_dir`, `opt_enriched_dir`, `opt_activity_dir`, `opt_ofi_l1_dir`, `opt_microdev_l1_dir`, `opt_greek_delta_dir`, `opt_ofi5_dir`, `opt_microdev5_dir`, `opt_depth_l5_dir` (CE minus PE; `_raw/_num/_den`) |
| options support | `opt_coverage_included/expected/status`, `opt_ce_contracts`, `opt_pe_contracts` (valid contract counts of the depth family), `opt_greek_delta_valid/expected`, `opt_depth_ofi5_contracts`, `opt_depth_microdev5_contracts`, `opt_depth_events` |

Options Total OFI5, MicroDev5 and Depth L5: per the design (section 2) the production Total grid displays only the `Depth L5` direction; OFI5 and MicroDev5 are displayed per fixed strike, not as Total. The library function `DepthSummaryCalculator.Direction` nonetheless returns `Ofi5Dir` and `MicroDev5Dir` over a basket (the Level-5 forward-prep dataset tool uses them), and these are the values exported as `opt_ofi5_dir` and `opt_microdev5_dir`. They are research columns computed by the production function, not metrics the production Dashboard shows for the Total grid, and nothing is claimed beyond that.

## Directional conventions and information families (verified against the production calculators)
Basket = the production Total basket (ATM +- 2, CE and PE sides; strategies use the bar-start band centre). "CE - PE" means the CE side value minus the PE side value, each built from its own pooled numerator and denominator by the production calculator; the exported `_raw/_num/_den` are those of the difference (`num = a - b`, `den = a + b`, ratio = num/den x 100 where the production metric defines it that way).
| Metric | Positive means | Family | Notes |
|---|---|---|---|
| fut_price_dir | window price displacement up | price | sign of displacement over the window |
| fut_strict_dir, fut_enriched_dir | net aggressor-classified traded volume is buying | traded flow | strict = classified trades only; enriched adds the production tick-rule enrichment; denominator = classified volume |
| fut_ofi_l1, fut_ofi5 | net bid-side order flow (buy pressure) | book/quote flow | not traded volume; OFI5 is price aligned over five levels with D10 bridging |
| fut_microdev_l1, fut_microdev5 | micro-price above mid (bid-heavy top of book) | book state | raw sign; the Dashboard displays standalone MicroDev inverted once; formula A (production) only |
| fut_depth_l5 | pooled event notional bid-heavy | book state (resting liquidity) | event based; never time weighted |
| opt_strict_dir, opt_enriched_dir | CE traded-buy flow exceeds PE traded-buy flow (bullish convention) | traded flow | CE - PE |
| opt_activity_dir | CE traded quantity rate exceeds PE quantity rate | traded activity (unsigned) | per-contract rate = traded quantity / activity duration; raw = CE sum - PE sum, denominator = CE sum + PE sum; carries no aggressor sign |
| opt_ofi_l1_dir, opt_ofi5_dir, opt_microdev_l1_dir, opt_microdev5_dir, opt_depth_l5_dir | CE side more bid-pressured than PE side (bullish convention) | book/quote flow and book state | OFI5 and MicroDev5 Totals are research columns (not displayed Totals in production) |
| opt_greek_delta_dir | mean CE absolute-delta percent change exceeds mean PE | **price confirmation** | see below |

## Greek Delta Dir: exact meaning and family
Per contract the percent change is `100 x (|delta_end| - |delta_start|) / |delta_start|`, where delta is the Black-Scholes delta computed from the contract's fresh quote mid, the band's synthetic underlying, time to expiry and the risk-free rate (the IV is solved from the same mid). The direction is the equal-weight mean of the CE percent changes minus the mean of the PE percent changes (not inverted since 2026-11-24).
It contains no traded quantity, no aggressor, no book size: it is a model transform of quoted PRICES. |delta| of a call rises when the option moves toward the money (underlying up, or its own price up) and |delta| of a put rises when the underlying falls, so CE - PE is positive when the quoted option prices move as an underlying rise would move them. It belongs to the **price-confirmation** family (a price-derived, model-dependent move indicator, sensitive to IV and time decay changes), NOT to traded flow. Its overlap with the futures price direction is expected and is a question for the later redundancy analysis; no correlation is measured here. A value that exists is not thereby reliable: it needs a fresh mid and an IV solution at both endpoints, and the export reports the count of rows with a value (`rows_with_greek_delta_change`) and the empty cells.

## Availability timestamps: actual versus reconstructed
`available_ist` (bar close availability) and `start_ist`/`end_ist` are RECONSTRUCTED from the frozen raw rows as the maximum of `ReceivedAt` and the exchange timestamp of the closing tick. The live service's publication time (`adaptive_bar_publications`) exists only in the daily research export of a live session and is not part of the frozen raw rows, so v3 never presents these as actual publication times. Every row in the coverage matrix states this basis.

## DTE buckets (calendar days; no trading-session DTE, no external holiday source)
`dte_calendar_days` = actual option expiry date minus trade date. Candidate buckets: DTE0 (expiry day), DTE1, DTE2+ (the actual expiry date is kept in `expiry`). The matrix counts eligible windows per bucket and window size; no DTE-specific calibration is done.

## DTE convention
`dte_calendar_days` = expiry date minus trade date in calendar days (0 on expiry day); the actual option expiry date is exported beside it. Trading-session DTE is NOT exported: it needs a holiday calendar that the recorded data does not carry (owner decision needed on the source).

## Versions
`session_metadata_v3.json` records `futures-depth5-v2`, `options-depth5-v2`, `option-strike-v3`, the futures microstructure version, the rolling-windows version and the exporter assembly version. A different rule is a new version; v2 rows are never relabelled.
