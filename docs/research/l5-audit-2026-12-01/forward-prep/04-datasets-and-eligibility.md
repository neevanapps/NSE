# Research datasets and session eligibility

Folder `datasets/`. Rebuild (no database, no network; output folder must be empty; rebuilt twice with identical files):

```powershell
cd D:/NiftySignal/research/L5-audit/2026-12-01/forward-prep
```

```powershell
dotnet build scripts/dataset/Dataset.csproj -c Release --artifacts-path "$env:TEMP/l5dataset"
```

```powershell
dotnet "$env:TEMP/l5dataset/bin/Dataset/release/Dataset.dll" scripts/dataset/config.json datasets-rebuild
```

The builder reads the audit export layout. Reading the new daily-export layout directly is not yet implemented.

## Sources and what is available

| Item | 30 Nov | 1 Dec |
|---|---|---|
| Futures bars, OHLC, volume, Strict, Enriched, OI | stored rows | stored rows |
| Five-level futures and option rows (attested only) | stored | stored |
| Level-1 OFI and MicroDev, futures and options | rebuilt from quotes (matches stored option rows exactly) | rebuilt from quotes |
| Option Strict, Enriched, Activity, Delta, price, OI | stored strike rows | **unavailable** (not exported; blank, never zero) |
| Production values logged at decision time | `logged_strategy_values.csv` | same: includes Activity, Delta, Enriched, price, OI directions on decision windows |
| Strategy (band) centre | stored | previous bar's close ATM; matches stored 265/265 on 30 Nov; blank for bar 209 per log |
| Paper events and decisions | database export | parsed from the Execution log |

Futures Level-1 values have no stored row here to compare with on either date; they use the same tracker and quotes that matched all 15,960 option rows.

## Parity (`parity.csv`)

39 checks, 85,442 comparisons, 0 mismatches: Level-1 rebuild vs stored rows; renumbered windows vs production 5/10 calculators; strategy-centre derivation; dataset vs values logged by the running service (to the 6 digits logged). The strategy metric `microdev_inv` is the negative of the summary MicroDev direction.

## Files

| File | One row per | Notes |
|---|---|---|
| `bars.csv` | date, bar | boundaries (`available_ist` = bar close, the earliest decision time), OHLC, volume, ATM, strategy centre, gap class and detail, row counts, censoring columns |
| `rolling.csv` | date, end bar, window (1, 3, 5, 10, Day), scope | scopes `futures`, `total_options_strategy` (what strategies decide on), `total_options_close_atm` (Dashboard summary). Each metric: `_raw`, `_num`, `_den`, `_pct` (= num/den x 100). Windows are aggregated from numerators and denominators by the release calculators; no averaging of percentages. 1 and 3 are research windows (calculator Day row over renumbered bars; Greeks by the fixed-window rule) |
| `basket.csv` | date, bar, basket, contract | token, symbol, strike, side, stored-row presence, event and transition counts |
| `contamination_manifest.csv` | non-clean bar | class and the gap |
| `session_manifest.csv` | date | counts and eligibility |
| `paper_events.csv`, `strategy_decisions.csv`, `health_events.csv` | event | actual paper activity; health lines are Execution lines (30 Nov: service log extract) |

Contract counts: `coverage_*` and `*_contracts` columns. Activity denominator for futures is summed bar duration; options Activity is a sum of per-contract rates (CE minus PE over CE plus PE). Freshness: `l1_usable_s` counts carried stale books (see the impact matrix); five-level snapshot age at bar close is in the audit's `derived/bar_quality.csv`.

## Eligibility rules (fixed before any outcome analysis)

1. Gap = receipt pause over 5 s (futures token, or all subscribed tokens), 09:15 to 15:30.
2. A bar is non-clean if it overlaps the gap or starts within 1 s after it ends (catch-up bar). Over 60 s = `outage`, else `short_gap`.
3. Bars closing after 15:30 = `after_1530_unassessed`.
4. `primary_clean` for a window = no non-clean bar anywhere in it. Bars are never renumbered across a gap.
5. 30 Nov short-gap subset: `short_gap_in_window=1` and `outage_in_window=0`.
6. 1 Dec: outage bars 206, 208, **209** (209 is the added exclusion). Day values from 206 are outage-contaminated; the strict clean Day set already ends at 196.
7. Forward outcomes: a horizon of h bars is valid only if h <= `clean_bars_ahead`; a time horizon must end before `next_gap_start_ist` and by 15:30. Censor, never impute.
8. Zero-duration bars stay (flagged). A missing value stays blank.
9. 1 Dec is expiry day: analyse separately, never pooled by default.

## Session eligibility

| | 30 Nov | 1 Dec (expiry) |
|---|---|---|
| Bars / clean | 266 / 247 | 268 / 255 |
| Short-gap / outage / after 15:30 | 7 / 0 / 12 | 7 / 3 / 3 |
| Zero-duration / ATM unavailable | 14 / 13 | 4 / 5 |
| Clean windows 1 / 3 / 5 / 10, futures | 247 / 233 / 221 / 200 | 255 / 239 / 228 / 207 |
| Clean windows 1 / 3 / 5 / 10, strategy options | 243 / 229 / 217 / 196 | 251 / 236 / 225 / 204 |
| Day clean through bar | 178 | 196 |
| Grade | degraded (short gaps) | degraded (outage), expiry |
