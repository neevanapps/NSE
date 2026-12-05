# Dataset v3 smoke export: 2026-09-22 only (owner runs; the full 17-session export waits for this review)

Separate raw root and output root, so nothing here touches the later full dataset. 22 Sep is a manifest development session and an expiry-day session (weekly expiry = trade date, DTE 0). A raw root with one date makes the Strong-threshold history uncalibrated for the day; that column family is irrelevant to the v3 metrics.
Read-only database use (the tool sets `SET TRANSACTION READ ONLY`); run outside market hours; the research cluster only (localhost:5432, `niftysignal_vm_copy`), never 5433.

```powershell
Set-Location 'C:\Users\user\NiftySignal-work\consolidation-20261205\research-wt'
```
```powershell
$env:NSE_RESEARCH_MANIFEST = 'D:\Projects\Research-data\nifty_research_v1\dev\manifest_dev.json'
```
```powershell
$env:NSE_RESEARCH_SESSION_REGISTRY = 'D:\Projects\Research-data\nifty_research_v1\dev\session_registry.json'
```
```powershell
dotnet build tools/ResearchDatasetExport -c Release
```
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- verify --date 2026-09-22
```
Connection string (research restore, read-only login if you have one; typed by you, never printed or stored by the tool):
```powershell
$env:ConnectionStrings__NiftySignalDb = '<your connection string to niftysignal_vm_copy>'
```
Freeze one date into the smoke raw root:
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- freeze --out D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3_smoke_raw --dates 2026-09-22
```
```powershell
Remove-Item Env:\ConnectionStrings__NiftySignalDb
```
Export it with the FULL checks (no --quick) into a separate output root:
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- export --out D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3_smoke_out --raw D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3_smoke_raw\raw --dates 2026-09-22
```
Coverage matrix and DTE counts for the session:
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- matrix --root D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3_smoke_out --out D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3_smoke_out\reports
```
If the export stops, run the same export command again: finished days are kept, an unfinished day is redone, and a day from other input or another exporter version is refused (never overwritten).

## What to look at (send back files, not ticks)
`days\2026-09-22\nifty_2026-09-22_session_metadata_v3.json`, `checks.md`, `checks.json`, `export_info.json`, `reports\session_coverage_matrix_v3.md`, and the first rows of `nifty_2026-09-22_rolling_windows_v3.csv`.
| Verify | Where |
|---|---|
| NIFTY future is the nearest-expiry NIFTY future (manifest: NIFTY29SEP26F, token 68407, expiry 2026-09-29); spot token 26000; only NIFTY weekly options of expiry 2026-09-22 (40 contracts in the master) | `raw\2026-09-22\manifest.json` (`futureToken`, `futureSymbol`, `futureExpiry`, `weeklyOptionExpiry`, `tokens`), `export_info.json` |
| Fixed13650 bars, 203 completed bars (manifest), bar boundaries consistent | `session_metadata_v3.json` (`completed_bars`), `checks.md` |
| Genuine Level-5 metrics (event based) | `futures_depth5_bars.csv`, `options_depth5_bars_long.csv`, metadata `futures_bars_with_valid_depth5_events`, `option_contract_bars_with_valid_depth5_events` |
| Greek Delta reconstruction coverage | metadata `rows_with_greek_delta_change` over `option_contract_bar_rows`, matrix class |
| Rolling 1/3/5/10/20 | `eligible_windows_by_size`, `rolling_windows_v3.csv` (`window_eligible`, `window_ineligible_reason`) |
| DTE | `dte_calendar_days` = 0 and `expiry` = 2026-09-22 in the rolling file; matrix DTE0 counts |
| Contamination flags | `window_feed_gap_bars`, `window_zero_duration_bars`, `window_max_gap_from_previous_s`; manifest: 2 zero-duration bars on 22 Sep |
| Metadata and checks | `checks.json` (all must pass), `session_metadata_v3.json` versions |
