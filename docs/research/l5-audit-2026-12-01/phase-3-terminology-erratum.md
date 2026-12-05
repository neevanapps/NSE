# Erratum: Activity Dir Phase 3 metric names (written 1 December 2026)

## The error

Phase 3 report text used the names **OFI5** and **MicroDev5** for what were **5-bar windows of the Level-1 total-option OFI Dir and MicroDev Dir**
(`ofi_dir5` = frame metric 255, `microdev_dir5` = frame metric 249; `scripts/diagnostics.py`).

In production, **OFI5** and **MicroDev5** are different metrics: they are computed event by event from the **top five depth levels**
(`futures-depth5-v2`, `options-depth5-v2`). The "5" is the number of price levels, not the number of bars. Phase 3 did not measure them, and did not measure Depth L5.

## Affected text

| Location in `phase-3/` | As written | Read as |
|---|---|---|
| `report.md` question 8, first bullet | "Strict, Enriched, OFI5 and the futures price change already agreed with the new direction on the bar before 15-16 of 19 baseline turns" | the 5-bar **Level-1** total-option OFI Dir (16 of 19) |
| `report.md` question 8, fourth bullet | "MicroDev5 opposed the direction at entry on 7 of 8 winners with a reading" | the 5-bar **Level-1** total-option MicroDev Dir |
| `scripts/diagnostics.py` docstring | "OFI5, MicroDev5" | the same two Level-1 5-bar metrics |

The table in question 8, `README.md` and the diagnostic CSV files use `ofi_dir5` / `microdev_dir5` or "total-option OFI, MicroDev Dir over 5 bars", which describe what was computed.
Within the same bullets and the table, the figures for `ofi_dir5` and `microdev_dir5` are Level-1 figures.

## What changes

- **Withdrawn:** any reading that Phase 3 examined five-level order flow, five-level MicroDev or five-level depth. If the Phase 3 diagnostics question was meant to cover the production five-level metrics, it was **not answered** for them.
- **Still valid, as statements about the Level-1 5-bar metrics:** the question 8 numbers (opposing shares, turns led, lead times, faded runs, large givebacks) and its conclusion "nothing usable yet".
- **Not affected:** all signals, trades, fills, P&L, session comparisons, execution-timing results, verification checks and the recommendation to keep `TOTAL_ACTIVITY_5_10` unchanged. None of them reads these columns.

Phase 4 disclosed the same point; it also used only Level-1 OFI / MicroDev (plus a September research quantity imbalance, which is not Depth L5).

The original Phase 3 files are preserved unchanged.
