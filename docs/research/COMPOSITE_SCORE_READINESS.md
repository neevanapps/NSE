# Composite-score research readiness, updated for dataset v3 (inputs only; no scoring, no outcomes, no weights, no thresholds)

Status words: AVAILABLE (exported), DERIVABLE, GAP, UNMEASURED (implemented and proven on the deterministic synthetic session; real-session coverage not measured because no market data was opened in this task).
Supersedes the earlier readiness note: its "D8 pending" statement was wrong (D8 formula A is the owner-approved production contract, see `D8_MICRODEV5_FORMULA_COMPARISON.md`), and its Greeks, OFI5/MicroDev5 and rolling-window gaps are now closed in code.
Related: `DATASET_V3_METRIC_DICTIONARY.md`, `SESSION_METRIC_AVAILABILITY_MATRIX.md`, `SESSION_REGISTRY.md`.

## Futures inputs
| Input | Status | Where |
|---|---|---|
| Price Dir, Strict Dir, Enriched Dir | AVAILABLE for N = 1, 3, 5, 10, 20 | `rolling_windows_v3.csv` `fut_price_dir`, `fut_strict_dir`, `fut_enriched_dir` (`_raw/_num/_den`); 5 and 10 tested equal to production windows |
| OFI (L1), OFI5 | AVAILABLE, UNMEASURED on real data | `fut_ofi_l1`, `fut_ofi5`; per-bar `ofi5_net/gross/ratio` in `futures_depth5_bars.csv` (production tracker, price aligned, D10 bridging) |
| MicroDev (L1), MicroDev5 | AVAILABLE, UNMEASURED on real data | `fut_microdev_l1`, `fut_microdev5` (production formula A, event based) |
| Depth L5 | AVAILABLE, UNMEASURED on real data | `fut_depth_l5`, EVENT based notionals (`depth_l5_imbalance_event`); time-weighted values only under `tw_` names |
| Activity Dir | DERIVABLE | `fut_activity_per_s`, `fut_volume`; no separate production futures Activity Dir exists, none invented |

## Total-options inputs (ATM +- 2 basket fixed at decision time)
| Input | Status | Where |
|---|---|---|
| Greek Delta Dir | AVAILABLE, UNMEASURED on real data | `opt_greek_delta_dir` (production `OptionDirectionRatios` semantics), from the six exported Greeks fields `os3_delta_*`, `os3_vega_*` |
| Strict, Enriched, Activity Dir | AVAILABLE | `opt_strict_dir`, `opt_enriched_dir`, `opt_activity_dir` |
| OFI (L1), MicroDev (L1) | AVAILABLE | `opt_ofi_l1_dir`, `opt_microdev_l1_dir` |
| OFI5, MicroDev5 | AVAILABLE as research columns | `opt_ofi5_dir`, `opt_microdev5_dir` come from the production `DepthSummaryCalculator.Direction`; the production Dashboard shows them per fixed strike and shows only Depth L5 as a Total, so these two are not a displayed production Total metric (see dictionary). Whether they enter the score is an owner decision |
| Depth L5 | AVAILABLE, UNMEASURED on real data | `opt_depth_l5_dir` |

## Supporting information
| Requirement | Status |
|---|---|
| Rolling 1/3/5/10/20 | AVAILABLE (production calculators over renumbered windows; no averaging of normalized percentages; ineligible windows keep a reason and empty values, never bridged or compressed) |
| Numerators, denominators | AVAILABLE (`_raw/_num/_den` per metric) |
| Event counts, valid contract counts | AVAILABLE (`*_events`, `opt_ce_contracts`, `opt_pe_contracts`, depth contract counts, Greek valid/expected) |
| Actual expiry, DTE | AVAILABLE as expiry date and calendar-day DTE; trading-session DTE needs a holiday-calendar source (owner decision) |
| Decision-time ATM basket and contract identities | AVAILABLE (`band_center_strike` chosen at the start of the window's last bar, `basket_ce_tokens`, `basket_pe_tokens`; no future ATM) |
| Timestamps | AVAILABLE (window start, end, `available_ist`) |
| Freshness, coverage, zero-duration, feed-gap flags, window eligibility | AVAILABLE |
| Session quality and authorization metadata, build and formula versions | AVAILABLE (`session_metadata_v3.json`; authorization taken from the registry authority) |

## Candidate dataset for the first statistical experiment (recommendation; nothing run)
The 17 authorized development sessions (15 manifest sessions plus 2026-11-30 and 2026-12-01, all previously examined, discovery use only), Fixed13650 bars, windows N = 5 and 10 first (the two production-verified sizes; 1, 3 and 20 are research windows), eligible windows only, DTE buckets DTE0 / DTE1 / DTE2+ reported separately, 2026-12-01 outage windows and event-dominated sessions flagged and kept out of pooled summaries unless shown separately. Metrics in the first experiment: those that the owner's real export shows complete or partial on enough sessions (`session_coverage_matrix_v3`); Greek Delta Dir is analysed as a price-confirmation metric next to the futures price direction, not as flow. Individual-metric distributions, DTE sensitivity, redundancy and normalization are the next task; no correlation-based selection yet.

## What is still not established
0. Real-data status of 2026-11-30 and 2026-12-01: raw five-level depth verified (`DATASET_V3_REAL_DATA_STATUS.md`); replayed values not yet compared with the persisted sidecar (needs the owner export).
1. **Real-data coverage of every v3 column** (Greeks, depth5, windows) is unmeasured: only the synthetic session ran. The 15 development sessions have no persisted L5 and no persisted Greeks; both come from replay and must be measured by an owner-authorized export (`SESSION_METRIC_AVAILABILITY_MATRIX.md`).
2. Sessions in the set that are event-dominated (2026-09-29, 09-30, 10-01) will lose many windows to the zero-duration rule; 2026-10-01 has a missing-entry-window basket.
3. Only 15 consumed development sessions are exportable; the first 11 carry the production Strong rule "uncalibrated" flag; 3 expiry-day sessions. No out-of-sample claim is possible from them, and 30 Nov and 1 Dec (genuine persisted L5 exist) are now authorized as previously examined development sessions (not validation).
4. The sign of every metric as a predictor is a hypothesis; normalization conventions are fixed per metric at scoring time, not here.
5. Trading-session DTE and the Fixed13650 split-event metadata (`bar_event_meta`, a separate product) are not part of v3.
No predictive outcomes were calculated, no weights or thresholds selected, no simulation run.
