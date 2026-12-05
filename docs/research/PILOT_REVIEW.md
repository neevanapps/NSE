# Pilot review (Development data; frozen rules unchanged; no tuning)

Pilot run of the frozen 32-variant matrix at commit `b980123` on the two pre-selected sessions. Files: `artifacts/research/` (local, not committed): `coverage-table.md`, `pilots.txt`, `sessions/*`, `pilot-report/research-results.md`. Written before the full run. **Status: independent recomputation from raw rows is still pending (section 3); the full run is not yet approved.**

## 1. Coverage and pilot selection

- 18 instrument-snapshot dates (2026-09-04 … 2026-10-01). **17 pass the gate**; 2026-09-04 is the only exclusion (opening coverage 5 of 15 minutes, opening volume 24,245: the freeze cannot be reconstructed).
- Every passing session: opening coverage 15/15 minutes, residual anchor ATM±2 (5 CE + 5 PE), opening volume 132,405–481,715, base bar volume 13,000–22,750. Expiry days among them: 09-08, 09-15, 09-22, 09-29.
- Pre-registered pilots (coverage facts only): **expiry 2026-09-22** (2,372,841 rows, 0 quarantined, 215 bars, 203 ready, first ready 09:31:11) and **non-expiry 2026-09-09** (2,361,702 rows, 0 quarantined, 151 bars, 130 ready, first ready 09:31:41; the earliest non-expiry date that passes, because 09-04 failed and 09-08 is an expiry day).
- Runtime: 7.4 and 6.2 minutes per session.

## 2. Checks done on the pilot files

| Check | Result |
|---|---|
| Causal chain, re-derived from the raw timestamps in the JSON (not from the stored flags) | 1,500 entries and 1,466 signal exits traced; **0 violations**; 0 entry fills in the instant of the signal bar; entry latency 1.0–4.9 s from intent to fill; every traced exit filled; exit first attempts and first fills exactly one second after the request in the printed samples |
| Representative traces | three printed and checked (CE and PE; 09-22 and 09-09): signal bar available → opportunity at the same instant → intent after the first qualifying quote → fill ≥ 1 s later; signal exit requested at the opposite bar's instant → order → first attempt +1 s → fill at that attempt; crossing record agrees with the sign of value minus reference |
| Straddle study | **recomputed independently** from `research-metrics-2026-09-22.csv`: N and mean absolute move equal the study's for 15/30/60 min (161/154/127 observations, 8.3927/11.9383/16.2225 bps). Observations whose horizon would end after 15:10 IST or past the data are excluded (38, 45 and 72 of the 199 straddle-valid bars); the endpoint is the first bar ending at or after the horizon, so a horizon is never shorter, but can be longer by up to one bar |
| Re-centre diagnostics | the band is re-centred at 10.8 % (09-22) and 15.4 % (09-09) of post-09:30 bars; only 49 % / 31 % of bars have no re-centre inside their 10-bar window. 53–93 % of relative-ratio crossings are flagged *affected* (32.5 % for the zero reference); the unaffected-signal trade counts are small (2–17 per variant), so the split cannot say much yet |
| Quotas | 0 unresolved positions; 0 zero-trade variant-sessions; 0 row quarantines |

## 3. Not yet done

- **Independent recomputation of metric values from the raw rows** needs the tick database, which the author's shell cannot reach. `scripts/research-verify.ps1` (mode `verify`, commit `7cd6263`) recomputes sampled bars from the raw rows with separate code (own Black-Scholes with a different normal CDF, IV bisection, time-to-expiry and bar aggregation): futures OHLC and the rolling return, the 09:30 anchor mids and IVs, CE/PE, directional and straddle residual percent. It is tested on the synthetic session (including a corrupted-quote negative test). **Not recomputed by anyone:** the strict buy/sell classification behind the futures strict ratio and the option band flow ratios (the logic has no second implementation).

## 4. Findings about the execution model (not defects; they shape how results must be read)

- **About half of all entries are partial** (53 % on 09-22, 48 % on 09-09): the level-1 displayed ask quantity limits the first fill and the remainder is not completed. Filled quantities are 65–650 (median 520 and 650). Rupee results therefore mix position sizes; per-trade results should also be read per unit.
- Positions often close in several exit fills (1,592 signal-exit fills for 1,072 positions on 09-22).
- Trade counts: 18 of 32 variants have a median above 15 trades per session (up to 59), above the 5–15 band; reported, not tuned.
- Capacity: 3,655 / 1,436 opportunity evaluations were blocked because the slot was busy (the Wait policy), 1,812 / 904 by the ask being above the limit.
- On 09-22 the exit driver skipped 90,654 unit checks because an exit order already reserved the whole position; harmless bookkeeping.

## 5. Defects found and fixed during the pilot (all in the run machinery; none in a metric or the engine)

1. `research-run.ps1`: a redirected `Start-Process` gave a null exit code (every gate looked failed, no pilot was selected). Fixed in `74875d8`.
2. `tools/TradingRunDiff`: the research branch was never inserted (a scripted multi-line edit matched nothing), so the first "research" runs executed the old CP5 comparison. Fixed in `b980123`; source-level wiring tests added; the run script now requires the result file.

## 6. Pilot results (reported, not used for any decision)

Across the two sessions: continuation variants had positive net in 12 of 16 cases and reversal in 2 of 16; the continuation/reversal pairs are near mirror images, as expected for opposite-side positions. Three variants are positive only because of their single best trade. With two sessions (one an expiry day) this supports nothing beyond "the machinery runs and the sign structure is consistent"; it is not evidence of an edge. All variants are in `pilot-report/research-results.md`.

## 7. Independent recomputation from the raw rows: done (commit `b33e61a`, run by the owner)

`scripts/research-verify.ps1` on both pilots, exit code 0 for both. 2026-09-22: 90 lines, 90 pass, 0 fail (sample bars 23, 63, 114, 165, 189, 195; 42,286 futures rows and 699,963 anchor-option rows read; 437 s). 2026-09-09: 90 lines, 90 pass, 0 fail (sample bars 28, 54, 87, 114, 119, 139; 44,126 and 682,678 rows; 396 s). Of the 90 lines per session, 18 are explicit "NOT recomputed" notes (strict-flow ratios, option band flows, bar volume), so **72 values per session were recomputed from raw rows and matched**: futures bar open/high/low/close for each 10-bar window (differences 0), the futures rolling return in bps (0), the ten 09:30 anchor mids (0) and implied volatilities (about 5e-10), and CE, PE, directional and straddle residual percent (about 1e-12 percentage points), i.e. the exported metric values equal an independent computation from the raw ticks at six bars per session spread across the day. Not covered: the strict buy/sell classification and the option band flow ratios (the futures strict ratio and the relative CE-PE ratio inputs), which remain unverified by any second implementation; bars other than the sampled ones.
