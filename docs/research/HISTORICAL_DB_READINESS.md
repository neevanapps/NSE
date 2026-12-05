# Historical tick database readiness for composite-score research (2026-12-05; readiness only)

Source named in the request: research PostgreSQL localhost:5432, `niftysignal_vm_copy` (not production 5433). **No database was queried**: I hold no connection string, and read-only database access was refused earlier in this work, so I did not retry; the checks are scripted for you to run (below). Everything in the tables is from the manifest, the migration history, the Level-5 audit files and the code, and says so.

## 1. Availability checks (scripts, nothing run)
Files in `docs/research/readiness/` (uncommitted): `session_readiness.sql` (one session: instruments and expiries, ticks by class, five-level book rows, level 1 vs levels 2 to 5 changes, cumulative-volume monotonicity, futures gaps and receive lag, Greek-input rows, spot) and `Check-HistoricalTicks.ps1` (loops the 15 manifest development dates one at a time, refuses port 5433 and market hours, writes counts only, one text file per date, no tick values). `inventory.sql` lists the instrument-master dates (row counts only) to cross-check with the manifest.
```powershell
Set-Location 'C:\Users\user\NiftySignal-work\consolidation-20261205\research-wt\docs\research\readiness'
```
```powershell
$sec = Read-Host 'research cluster password' -AsSecureString; $env:PGPASSWORD = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec)); Remove-Variable sec
```
```powershell
.\Check-HistoricalTicks.ps1
```
```powershell
Remove-Item Env:\PGPASSWORD
```
Send back the `readiness_<date>.txt` files (numbers only). Content queries are limited to the 15 authorized manifest dates; no sealed or unauthorized date is queried for content.

Resume: a report counts as done only when complete (all sections and the final `end,,complete,1` row); reports are written as `.partial` and renamed after psql exit 0 and validation; incomplete older files are renamed `*.invalid-<time>`; re-running resumes safely. Tested on a synthetic scratch cluster (success, connection failure, SQL failure, interrupted, rerun).

## 2. Authorized session inventory (metadata)
| Group | Dates | Authorized | Source of ticks |
|---|---|---|---|
| Manifest development | 15 (2026-09-10 .. 10-01) | yes (ADR-004, consumed, discovery only) | research restore `niftysignal_vm_copy` |
| Retroactive development (applied today) | 2026-11-30, 2026-12-01 | yes (previously examined, not validation) | **production database only**: the restore ends 2026-10-30, so these two are NOT in `niftysignal_vm_copy`; freeze reads the production DB read-only (runbook step 2) |
| Intermediate validation | 4 (10-05 .. 10-09) | no (sealed) | not queried |
| Forward validation candidates | 15 (10-12 .. 11-23) | no (reserved) | not queried |
| Restricted robustness only | 5 | no | not queried |
| Unclassified 3, 4 Dec and others | | denied | not queried |
Counts: physically available per `inventory.sql` (to measure); authorized 17; of those the research restore can serve 15; the other 24 manifest-classified dates stay untouched and are not reclassified.

## 3. Metric reconstruction feasibility (d035940 calculators, Fixed13650)
| Item | Feasible from history | Basis |
|---|---|---|
| Futures bars, Price/Strict/Enriched Dir, OFI L1, MicroDev L1 | yes, replay of frozen ticks through the production engine | dataset v2, tested |
| OFI5, MicroDev5 (formula A), event-based Depth L5, futures and options | yes IF depth rows are genuine; replay uses the production feed (depth-originated rows only) | tested on the synthetic session; raw depth verified genuine for 30 Nov and 1 Dec; the 15 older sessions are unmeasured |
| Greek Delta Dir | only where fresh quote mids, a spot/synthetic underlying and an IV solution exist at both endpoints | no persisted Greeks before the 2026-10-28 migration; coverage per session = `rows_with_greek_delta_change` after export |
| Rolling 1/3/5/10/20 | yes, production calculators over renumbered windows; contaminated windows kept ineligible, never bridged | tested equal to production for 5 and 10 |
| Contract identities, expiries, DTE | from the instrument master (`AsOfDate` rows) | exported per row |
| Persisted Level-5 | none for the 15; present for 30 Nov and 1 Dec (sessions 70 and 72) | audit manifests |

## 4. Comparability
Reconstructed rows are labelled by the matrix (`source` column: "reconstructed by replay" vs "persisted L5 exists (compare)"); only 30 Nov and 1 Dec can be compared (`compare-l5`). Expected differences to examine, not assumed: persisted sessions came from builds b2cfa74 (30 Nov) and 491812b (1 Dec) while replay runs d035940; live feed gaps and 1 Dec outage; thinner 1 Dec option books (3.4 percent of rows below five levels); basket composition at the bar-start band centre; Greek inputs (live used fresh mids). Unsupported observations are ineligible windows with an empty value and a reason, never filled.

## 5. Counts still to be measured
Usable rolling observations by metric, window and DTE bucket and Level-5 and Greek coverage per authorized session come from `matrix` after the export (`DATASET_V3_EXPORT_RUNBOOK.md`); I will not state numbers before they are measured. Sessions are processed one at a time in the readiness script; the exporter processes all dates in one run because its root files are written once (a one-date smoke export is the per-session alternative); outputs are compact bar-level CSVs, no tick dumps.

## 6. Recommended calibration dataset (provisional)
The 17 authorized sessions, Fixed13650, eligible windows only, DTE0 / DTE1 / DTE2+ separate, 1 Dec outage windows and event-dominated sessions (29 Sep, 30 Sep, 1 Oct) flagged; finalized from the measured matrix.

## 7. Limitations
Real coverage is unmeasured; 30 Nov and 1 Dec are not in the research restore; only 15 sessions plus 2 are authorized, all previously examined (no out-of-sample claim); trading-session DTE not available; no formula, threshold or weight work was done. The Dashboard live composite line is out of scope here.

## Findings from the first 15 readiness reports and corrections (2026-12-05)
Root cause of the scoping artifact, confirmed in the implementation (not assumed): the first `session_readiness.sql` classified instruments by `InstrumentType` alone. It did not filter `Underlying = 'NIFTY'`, did not choose the designated future (nearest-expiry NIFTY future, as `LiveFeatureEngine` and the exporter's `Stage1.ResolveAsync` do), and did not restrict options to the nearest weekly expiry. From 2026-09-22 the instrument master holds three futures (two expiries; one is another underlying or a later NIFTY expiry) and four option expiries, so counts mixed them. Its window functions were also unpartitioned: the volume check was `lag("Volume") OVER (ORDER BY "Id")` across all futures (reproduced on synthetic data: 61 false "decreases"), and the gap check ordered all futures' ticks together, which HIDES a single future's gap when another future ticks in between. The spot class (all `InstrumentType` 0) and Greek-input counts were not token-scoped either. The depth-change query was already partitioned by token.
Consequences: the report totals (101 M observations, 91.9 M option ticks, 30.4 M level 2 to 5 changes), the volume decreases of about 28,000 to 32,000 per session from 22 Sep, and every futures gap and late-tick figure from 22 Sep are NOT valid. The figures for 10, 11, 15 to 18 and 21 Sep are valid (one future, 80 options = the nearest two expiries, partitioned by construction, and equal to the manifest: 39 s gap on 10 Sep, 17 s on 21 Sep).
Fix: the SQL now selects exactly the exporter's frozen token set (NIFTY spot 26000, VIX 26017, the nearest-expiry NIFTY future, NIFTY options of the nearest expiry with a strike), reports what the master holds and what was excluded (`master` section), and partitions every window function by token. Verified on a synthetic scratch database holding a second NIFTY future with decreasing volume, a BANKNIFTY future and a later-expiry option: only the designated instruments are counted. The script requires the new `master` section, so every old report is invalidated and re-run automatically.
Data quality (retained, not excluded): 10 Sep 39 s and 21 Sep 17 s gaps and 11 Sep 6 ticks received 10 s or more late (max 12.7 s) are single-future facts. The 28 Sep (309 late, 35.3 s) and 1 Oct (136 late, 23.3 s) figures came from the mixed futures and must be re-measured on the designated future. CORRECTION 2026-12-05: the exporter flag `window_feed_gap_bars` only counts production FeedGap events, which the replay never supplies, so it is 0 on real data; gap contamination is applied by the research eligibility mask v2 (`tools/ResearchAnalysis`, futures receipt pause over 5 s plus 1 s catch-up rule). late receipt delays `available_ist` (availability = max(received, exchange)) and never moves a value earlier. The existing 29 Sep, 30 Sep and 1 Oct quality flags are unchanged.
Exporter instrument selection (checked in code): the future is the nearest-expiry NIFTY future of the day's instrument master (same rule as production), spot is token 26000, VIX 26017, options are NIFTY options of the smallest listed expiry with a strike; Fixed13650 bars are built from that one future token; the weekly expiry and the future come from the master of the day, never from later ticks, so nothing selects a contract with future information. Per-bar band centres use the bar-start spot. The readiness SQL was the only affected piece.

## Invalidated statistics and remaining contamination limitations (2026-12-05)
Invalidated: every readiness report produced by the first `session_readiness.sql` for 2026-09-22 and later (mixed instruments, unpartitioned window functions), and all totals derived from them. They must not be cited. Reports before 22 Sep are consistent with the manifest. The script now rejects any report lacking the `master` section, so old reports are renamed `*.invalid-<time>` and re-measured.
Corrected semantics: all counts are for the exporter's frozen token set only (NIFTY spot 26000, VIX 26017, designated nearest-expiry NIFTY future, NIFTY options of the nearest expiry with a strike); every volume, gap and transition window function is partitioned by token.
Limitations that remain, stated plainly:
- Feed gaps are detected on the designated future only. Option-only gaps (a quiet or stale option contract while the future ticks) are not flagged as a window contamination; they show up only as missing or stale depth/Greek inputs per contract.
- Late ticks (received well after the exchange timestamp) delay `available_ist` but the value itself is kept; the data cannot show whether a late tick was a transport delay or an exchange-side delay.
- Recorded broker disconnections: where no connection log exists for a historical session, a disconnect is visible only as a gap in ticks. A silent period shorter than the research receipt-gap rule (5 s), or one covered by other ticks, is not detectable.
- Volume decreases and gaps are measured on stored receipts; ticks never stored cannot be measured.
- No whole session is excluded; the 29 Sep, 30 Sep and 1 Oct quality flags are retained unchanged.
- Dataset V2 files and columns are untouched; V3 columns and files are additive (`window_feed_gap_bars` is a new V3 column only).
