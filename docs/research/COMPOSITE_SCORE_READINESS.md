# Composite-score research readiness (inputs only; no scoring, no outcomes, no weights, no thresholds)

Scope: can the ACTIVE research tooling (`tools/ResearchDatasetExport` dataset v2, NiftyResearch dev extract) produce the proposed inputs for eligible `Fixed13650` sessions?
Method: static review of the exporter's column catalogue (`Columns.cs`, `ColumnsV2.cs`, `OptionLong.cs`, `Docs.cs`), the production engine code at d035940, `docs/TOP5_MICROSTRUCTURE_DESIGN.md`,
and the Dashboard tests. No market data was read; one probe on the synthetic test session (described under Greeks). Status words: AVAILABLE (exported as is), DERIVABLE
(components exported, formula must be applied in research), GAP (not exported; needs an owner-approved dataset change), UNVERIFIED.

## Eligible sessions
Only the 15 manifest development sessions (2026-09-10 .. 2026-10-01, all "consumed", discovery use only) can be exported (see `SESSION_ELIGIBILITY_AND_EXPOSURE.md`). Consequences for the later calibration work:
only 15 sessions of history for Q90/Tanh; the first 11 dates carry the production Strong rule "uncalibrated" flag; DTE-specific calibration is thin (expiry-day sessions in this set: 09-15, 09-22, 09-29).
The local database copy has ticks for 2026-09-04 .. 2026-10-30 only (design doc, Phase 0); depth columns were populated on all 32 of those sessions; later sessions cannot be replayed locally and are denied anyway.

## Futures inputs
| Input | Status | Source columns (dataset v2) | Notes |
|---|---|---|---|
| Price Dir | AVAILABLE (1-bar sign derivable, 10-bar given) | `price_direction` (sign of window displacement, rolling 10), `price_displacement`, `bar_price_change`, `bar_return_pct`, `return_bps` | Convention: +1 up, -1 down. |
| Enriched Dir | AVAILABLE | `enriched_delta_direction`, `enriched_delta`, `enriched_delta_ratio`, `enriched_buy/sell/unknown_vol` (bar), `froll_*` (10-bar) | Strict variants also exported (`strict_*`). Numerator `enriched_delta`, denominator `volume` / classified volume. |
| OFI5 | GAP | exported `fmicro_ofi`, `fmicro_gross_ofi`, `fratio_ofi_num/den/pct` are LEVEL-1 (top-of-book) OFI | OFI5 (top-5, price-aligned, `Ofi5`, `GrossOfi5`) exists in production only from the depth5 sidecar (`futures-depth5-v1`, live since the Nov depth5 release) and is not computed by dataset v2. Needs a replay with the production depth5 classes (as `tools/L5Audit/scripts/replay` does) or an exporter extension. Raw five-level books exist in the recorded ticks of the development sessions. |
| MicroDev5 | GAP | exported `fmicro_microdev_*`, `fratio_microdev_num/den/raw/pct/weight` are LEVEL-1 | MicroDev5Proxy = HS1 x (Qb - Qa)/(Qb + Qa) is design-recommended and its formula decision (D8) was pending owner approval in the design doc; not in the exporter. |
| Depth L5 (alternative) | PARTIAL | `fdepth_imbalance_d5`, `fdepth_imbalance_d5_time_weighted`, `fdepth_imbalance_d5_usable_s`, `fdepth_bid/ask_cum_l1/l5`, `fdepth_book_age_end_s`, `fdepth_book_states` | Quantity-based imbalance only. The production "Notional Depth Imbalance L5" needs per-level prices, which the futures export does not carry, so notional L5 is a GAP. |

## Total-options inputs
| Input | Status | Source | Notes |
|---|---|---|---|
| Greek Delta Dir | GAP (blocking) | none | Definition (Dashboard, `NSE_WEEKEND_REPLAY_ACCEPTANCE_MANDATE.md`, tests): raw `Average(CE delta change %) - Average(PE delta change %)` over the band, not inverted since 2026-11-24 (IV/Vega stay inverted), built from the per-strike `DeltaStart/DeltaEnd/DeltaChange` of the strike bar. Those are exactly the six fields declared "NOT EXPORTED" in `Docs.cs`. The exported `ce_delta_pct`/`pe_delta_pct` are residual PRICE percentages, not Greek delta, and must not be substituted. See Greeks below. |
| Activity Dir | DERIVABLE | per-contract long file: `os2_activity_per_s`, `os2_trade_updates`, `os2_total_quantity`, `os2_strict/enriched_*`; band-level `band_bar_ce_qty`, `band_bar_pe_qty`, `band_roll_ce_qty`, `band_roll_pe_qty`, `band_vol_pcr_bar/roll10` | The exact Activity Dir formula (CE vs PE, bar vs rolling) must be fixed from the Dashboard/Activity Dir research code before use; not re-derived here. |
| OFI5 | GAP | exported `os2_net_ofi`, `os2_gross_ofi`, `os2_ofi_transitions` are level-1 | Per-contract OFI5 exists only in `option-depth5-v1`; the design explicitly does not sum OFI5 across contracts (unit mixing), placement is per-strike/fixed-strike only. A TOTAL OFI5 is therefore not a defined production metric. |
| MicroDev5 | GAP | `os2_microdev_time_weighted`, `os2_tob_time_weighted` are level-1 | Same status as futures; the design places MicroDev5Proxy in the futures grid and not in TOTAL options. |
| Depth L5 (alternative) | PARTIAL | long file `depth_bid/ask_price_l1..l5`, `depth_bid/ask_qty_l1..l5`, `depth_imbalance_d1/d3/d5`, `depth_age_end_s` | Bar-END snapshot only (not time-weighted); notional is derivable from the exported prices and quantities at the end snapshot. The design's time-weighted notional DI5 is not exported. |

## Supporting information
| Requirement | Status | Detail |
|---|---|---|
| Rolling 1, 3, 5, 10, 20-bar values | PARTIAL | 1-bar: bar columns. 10-bar: `froll_*` (production rolling window = 130,000 units = 10 bars, `window_bars`). 3, 5, 20: not exported; derivable only for additive components (buy/sell/unknown volume, volume, trade updates, level-1 OFI nets) as NEW bar-count windows per session; ratios must be rebuilt from summed numerators/denominators, not averaged. Ratios already computed by production on a 10-bar window cannot be re-windowed. A bar-count window is not a fixed duration (mandate: report elapsed seconds, `duration_s`). |
| Numerators and denominators | PARTIAL | futures OFI/MicroDev: `fratio_*_num/den`; flow: buy/sell vols and `volume`; options: per-contract components. Missing for Greek delta (gap), for top-5 metrics (gap). |
| DTE and actual option expiry | AVAILABLE | `dte_days`, `expiry` (long), `band_expiry`, `future_expiry`, `weekly_option_expiry`, `option_expiry_timestamp`, `option_expiry_dte_days`. Weekly expiry is derived from the instrument master, never from a weekday (mandate 16.5). |
| Valid contract counts | PARTIAL | `band_ce/pe_tokens`, band contract totals, `univ_token_count`, `univ_tokens_observed`, `ce_n_stale`, `pe_n_stale`, `*_n_in_band_but_stale`. No single "valid contracts used" count per metric. |
| Data availability timestamps | AVAILABLE | `start/end_utc`, `end_ist`, `available_ist` (bar close = earliest decision time), `end_event_received_utc`, `end_event_exchange_ts_ist`; availability = max(received, exchange). |
| Session eligibility | GAP | the exporter now refuses ineligible sessions, but the output files do not carry the manifest's partition / exposure class per session. Recommended additive column or manifest copy in `session_state` (needs approval). |
| Gap contamination flags | PARTIAL | `gap_from_previous_s`, `flag_bar_valid`, `flag_zero_duration`, `flag_pre_0930`, `flag_crosses_0930`, `fmicro_invalid_book_*`, quote ages; the per-session restricted status (tick gap >= 60 s, late start, early end) lives in the manifest, not in per-bar flags. Event-dominance / split-bar metadata (`bar_event_meta`) is produced by the NiftyResearcher dev dataset (`nifty_research_v1/dev/bar_event_meta`), not by dataset v2; both products are needed. |
| Metric coverage and freshness | AVAILABLE | `coverage.csv`, `dashboard_coverage.csv/.md`, `metric_dictionary.*`, quote ages (`quote_age_s`, `max_quote_age_s`, `spot_age_*`, `fdepth_book_age_end_s`, `os2_quote_age_end_s`, `depth_age_end_s`). |
| Directional conventions | DOCUMENTED, mixed | Futures: price/strict/enriched direction +1 = up; OFI positive = buy pressure. MicroDev: raw positive = bid-heavy but the Dashboard displays it inverted ("MicroDev (Inv)"). Options: Greek Delta Dir = raw CE minus PE (bullish positive); IV and Vega Direction remain inverted. Each metric's sign must be fixed explicitly at normalization time; options "direction" for OFI/MicroDev/Depth needs an owner-confirmed CE-minus-PE or call-put-aware convention. |

## Greeks (the six fields declared not exported)
`DeltaStart`, `DeltaEnd`, `DeltaChange`, `VegaStart`, `VegaEnd`, `VegaChange` of `AdaptiveOptionStrikeBarRow`.
- Absence DOES affect the proposed Greek Delta Dir input: it is defined from these per-strike delta changes; there is no substitute in the export and none was invented.
- They are not stored for development sessions: the Greeks migration is `20261028130033_AddSpotAtmRuleAndStrikeGreeks`, so persisted rows start with the late-October builds and earlier rows are version v2 without Greeks. They must be recomputed by replay.
- Replay can produce them: `AdaptiveStrikeProjection` computes Black-Scholes delta/vega from the fresh mid, the band's synthetic underlying, time to expiry and the risk-free rate, together with the IV already exported (`os2_iv_*`). Probe on the synthetic test session replayed through the d035940 engine: 2080 strike rows, `DeltaChange` and `VegaChange` and `IvChange` populated in 826 rows (null when there is no fresh mid or no IV solution, never zero), `DeltaEnd` in 913. Real-session coverage is UNVERIFIED (needs an eligible development export).
- Required change (needs owner approval, versioned dataset v3): add `os2_delta_start/end/change` and `os2_vega_start/end/change` to the long file with the existing null-not-zero rule, map them in the coverage report, add an additive causality test, and rebuild Greek Delta Dir at bar level as the CE-minus-PE average of the per-contract delta change %.

## Missing inputs and exporter limitations (summary)
1. Greek Delta Dir (and Vega Dir): six Greeks fields not exported. Blocking for that input.
2. OFI5, MicroDev5 (futures) and the depth5 notional/time-weighted measures: not in dataset v2 (level-1 only); need depth5 replay or exporter extension; MicroDev5 formula pending owner decision D8.
3. Rolling 3, 5, 20: not exported; derivable for additive components only; production ratios exist for 10 bars only.
4. Per-session eligibility/exposure and partition are not stamped into outputs.
5. No unified valid-contract count per metric.
6. Fixed13650 split-event metadata (`bar_event_meta`) comes from a separate product.
7. Only 15 consumed development sessions are exportable (calibration depth, DTE regimes, no out-of-sample claim possible).
8. Tooling that would produce more (Trading.Research, DayCsvExport) is staged unbuilt (`research-staging/README.md`).
No predictive outcomes were calculated, no weights or thresholds were selected.
