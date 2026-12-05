# Session-level metric availability (15 authorized development sessions)

Authorized sessions only (manifest `development` partition, ADR-004). Sources: the manifest's per-session metadata (read as metadata only), the migration history of the production schema, and `docs/TOP5_MICROSTRUCTURE_DESIGN.md` Phase 0.
**No market data of any session was opened or exported in this task**: the exporter run needs the owner's database access or the frozen raw files, and my attempt to read the research data folder's dataset directory was denied (not retried). So the columns marked "measured by the run" are unmeasured here, and no limitation is hidden by assumption.

## Update 2026-12-05
Two further sessions are authorized (2026-11-30, 2026-12-01; retroactive development, previously examined). For them real depth was measured from the audit raw files: see `DATASET_V3_REAL_DATA_STATUS.md` (genuine five-level books, level 2 to 5 movement present; persisted L5 exists; 1 Dec has thinner option books). For the 15 older sessions nothing new could be measured. The coverage matrix is produced from the owner's export with the `matrix` command (`DATASET_V3_EXPORT_RUNBOOK.md`).

## What is established without opening data
| Capability | 15 development sessions (2026-09-10 .. 2026-10-01) | Basis |
|---|---|---|
| Genuine persisted Level-5 sidecar metrics | **none of the 15** | the depth5 sidecar tables were created by migrations of 2026-11-24 (futures, options) and 2026-11-25 (event-based columns); the sessions predate them; persisted L5 exists only for sessions from late November (30 Nov and 1 Dec verified by the audit, both unauthorized) |
| Raw depth sufficient for offline reconstruction | **expected for all 15, to be confirmed by the run** | design Phase 0: depth columns populated on all 32 local sessions (2026-09-04 .. 2026-10-30); only depth-originated rows are used; the exporter reports `no_depth_events`, `invalid_snapshots` and `feed_gap_events` per bar |
| Required Greeks fields persisted | **none of the 15** | migration `20261028130033_AddSpotAtmRuleAndStrikeGreeks`: rows persisted before it carry no Greeks; they must be recomputed by replay (`os3_*`) |
| Greeks by replay | **expected where fresh mids and IV solutions exist, to be confirmed by the run** | synthetic probe 826 of 2080 strike rows had a delta change; real coverage is `rows_with_greek_delta_change` in each session's `session_metadata_v3.json` |
| Sufficient clean observations | **session-dependent, see table** | futures feed facts below; window eligibility is counted by the run (`eligible_windows_by_size`) |

## Per-session facts from the manifest (futures feed and bars)
| Session | Futures status | Completed bars | Zero-duration bars | Max tick gap (s) | Event-dominated | Fixed-contract coverage % | Dynamic basket strict | Persisted L5 | Persisted Greeks | Raw depth | Eligible windows (N=1,3,5,10,20) |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 2026-09-10 | PRIMARY_ELIGIBLE | 121 | 0 | 39 (1 gap >= 30 s) | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-11 | PRIMARY_ELIGIBLE | 233 | 0 | 5 | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-15 | PRIMARY_ELIGIBLE | 262 | 0 | 7 | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-16 | PRIMARY_ELIGIBLE | 146 | 1 | 2 | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-17 | PRIMARY_ELIGIBLE | 136 | 0 | 2 | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-18 | PRIMARY_ELIGIBLE | 107 | 3 | 3 | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-21 | PRIMARY_ELIGIBLE | 114 | 0 | 17 | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-22 | PRIMARY_ELIGIBLE | 203 | 2 | 3 | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-23 | PRIMARY_ELIGIBLE | 128 | 2 | 2 | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-24 | PRIMARY_ELIGIBLE | 313 | 1 | 3 | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-25 | PRIMARY_ELIGIBLE | 266 | 3 | 3 | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-28 | PRIMARY_ELIGIBLE | 326 | 7 | 2 | no | 100 | yes | no | no | expected | measured by the run |
| 2026-09-29 | PRIMARY_ELIGIBLE | 367 | 34 | 2 | **yes** | 100 | yes | no | no | expected | measured by the run |
| 2026-09-30 | PRIMARY_ELIGIBLE | 274 | 14 | 3 | **yes** | 100 | yes | no | no | expected | measured by the run |
| 2026-10-01 | PRIMARY_ELIGIBLE | 413 | 15 | 2 | **yes** | 100 | **no** (2 missing entry-window minutes) | no | no | expected | measured by the run |

Reading: the three last sessions are event-dominated (many zero-duration bars from multi-bar source events), which the windows' zero-duration rule will exclude; 2026-10-01 has a missing-entry-window dynamic basket and 2026-09-10 has a 39 s futures gap. The first 11 dates carry the production Strong rule "uncalibrated" flag.
Expiry-day sessions in this set (DTE 0): 2026-09-15, 09-22, 09-29 (design and manifest facts); DTE-specific calibration is thin.

## How the missing measurements are produced (owner action; nothing here was run)
Authorize and run the existing exporter over the frozen development raw files (read-only on the source; outputs to a new folder), then read each session's `session_metadata_v3.json` (`futures_bars_with_valid_depth5_events`, `option_contract_bars_with_valid_depth5_events`, `rows_with_greek_delta_change`, `eligible_windows_by_size`) and `checks.json`. The exporter refuses unauthorized sessions before reading anything. If raw depth or Greeks are missing for a session, the corresponding columns stay empty and the session is reported as limited; eligibility checks are never weakened and no substitute data is generated.

```powershell
$env:NSE_RESEARCH_MANIFEST = 'D:\Projects\Research-data\nifty_research_v1\dev\manifest_dev.json'
```

```powershell
dotnet run -c Release --project tools/ResearchDatasetExport -- export --out <new empty output folder> --dates 2026-09-22
```
(`--out` must be a new folder; `export` reads the frozen raw rows created earlier by `freeze`; use the owner's existing frozen root where one exists.)
