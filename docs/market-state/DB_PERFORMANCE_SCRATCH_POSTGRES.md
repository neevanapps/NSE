# Market State V1 — DB-backed performance (scratch PostgreSQL)
Scratch cluster: PostgreSQL via NSE_ADAPTIVE_MIGRATION_TEST_DB (loopback). Observer database `ms_perf_obs_b42cc0ab2643` migrated with the real migrations; Ticks database created with EnsureCreated (model indexes, no Timescale). Session 1 of 2026-12-05, 68 completed bars after the first 300 s, 15 strikes x CE/PE, 130-volume bars, no depth-5 rows.
Service clock shifted by 10.42 h (models 10:00 IST) so the run is independent of the real time of day.

## 0. Baseline (feature disabled / existing Dashboard read)

With `MarketState:Enabled=false` the service issues **0 queries** (it returns before touching a database; unit-tested). For scale, the existing Home page snapshot read (`LoadSnapshotAsync(10)`), 20 calls:
latency p50 9.8 ms, p95 253.0 ms; 340 statements (17.0 per call), 7 ms total DB time.

## 1. Start-up reconciliation / backfill

68 bars published before the start; first full view with 201 records (201 recovered, 0 observed_live) after **2255 ms**; process CPU 9094 ms; managed heap delta 263.9 MB.
Statements (pg_stat_statements, this phase only, after 1.5 s of further polling):

| calls | total ms | mean ms | rows | blks hit | blks read | statement |
|---:|---:|---:|---:|---:|---:|---|
| 1 | 7.7 | 7.671 | 816 | 97 | 0 | `SELECT a."Id", a."ActivityPerSecond", a."BarSeq", a."DeltaChange", a."DeltaEnd", a."DeltaStart", a."EndAvailableAtUtc", a."EnrichedBuy", a."EnrichedDe…` |
| 1 | 0.2 | 0.163 | 68 | 3 | 0 | `SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."E…` |
| 1 | 0.1 | 0.098 | 68 | 2 | 0 | `SELECT a."Id", a."BarSeq", a."BookStateChanges", a."GrossOfi", a."InvalidBookEvents", a."InvalidBookSeconds", a."MetricsVersion", a."MicroDevChange", …` |
| 2 | 0.1 | 0.049 | 68 | 9 | 0 | `SELECT a."BarSeq", a."Digests" FROM adaptive_strike_attestation AS a WHERE a."SessionId" = $1 AND a."MetricsVersion" = $2 AND a."BarSeq" <= $3` |
| 3 | 0.1 | 0.020 | 137 | 6 | 0 | `SELECT a."SessionId", a."BarSeq", a."PublishedAtUtc", a."UnverifiedReason", a."Verified" FROM adaptive_bar_publications AS a WHERE a."SessionId" = $1 …` |
| 2 | 0.1 | 0.026 | 20 | 6 | 0 | `SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."E…` |
| 2 | 0.1 | 0.026 | 2 | 4 | 0 | `SELECT a."Id", a."AtmRuleVersion", a."BaseBarVolume", a."BuildUtc", a."CreatedAtUtc", a."EstimatedFullDayVolume", a."EstimatorInputOpeningVolume", a."…` |
| 1 | 0.0 | 0.033 | 68 | 10 | 0 | `SELECT a."BarSeq", a."CenterStrike", a."BandAvailable" FROM adaptive_option_band_bars AS a WHERE a."SessionId" = $1 AND a."BarSeq" >= $2 AND a."BarSeq…` |
| 2 | 0.0 | 0.011 | 2 | 2 | 0 | `SELECT a."Id", a."CurrentPartialBarStartedAtUtc", a."CurrentPartialBarVolume", a."LastCompletedBarSeq", a."LastError", a."LastHeartbeatUtc", a."LastPr…` |
| 2 | 0.0 | 0.005 | 0 | 4 | 0 | `SELECT a."BarSeq" FROM adaptive_projection_health AS a WHERE a."SessionId" = $1 AND a."Component" = $2 AND a."Version" = $3 AND a."BarSeq" = ANY ($4)` |
| 1 | 0.0 | 0.006 | 0 | 2 | 0 | `SELECT a."BarSeq", a."Version", a."Detail" FROM adaptive_projection_health AS a WHERE a."SessionId" = $1 AND a."Component" = $2 AND a."BarSeq" <= $3` |
| 1 | 0.0 | 0.006 | 0 | 2 | 0 | `SELECT a."Id", a."AskNotionalEventSum", a."AskNotionalTimeWeighted", a."BarSeconds", a."BarSeq", a."BidNotionalEventSum", a."BidNotionalTimeWeighted",…` |
| **21** | **8.3** | | 1249 | 151 | 0 | **all statements (14 distinct)** |

[diag] mode=Running state=Interrupted message="" records=201 maxBar=67 persistence=Healthy/

## 2. Idle polling (no new bar), 30 s at PollSeconds=1

133 statements in 30 s = 4.4/s; DB execution time 4 ms total (0.13 ms/s); process CPU 44906 ms (149.48% of one core). Includes one 20 s recheck that re-reads the last 40 bars.

| calls | total ms | mean ms | rows | blks hit | blks read | statement |
|---:|---:|---:|---:|---:|---:|---|
| 1 | 1.5 | 1.495 | 744 | 97 | 0 | `SELECT a."Id", a."ActivityPerSecond", a."BarSeq", a."DeltaChange", a."DeltaEnd", a."DeltaStart", a."EndAvailableAtUtc", a."EnrichedBuy", a."EnrichedDe…` |
| 30 | 0.8 | 0.025 | 30 | 60 | 0 | `SELECT a."Id", a."AtmRuleVersion", a."BaseBarVolume", a."BuildUtc", a."CreatedAtUtc", a."EstimatedFullDayVolume", a."EstimatorInputOpeningVolume", a."…` |
| 30 | 0.7 | 0.024 | 300 | 90 | 0 | `SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."E…` |
| 30 | 0.3 | 0.010 | 30 | 30 | 0 | `SELECT a."Id", a."CurrentPartialBarStartedAtUtc", a."CurrentPartialBarVolume", a."LastCompletedBarSeq", a."LastError", a."LastHeartbeatUtc", a."LastPr…` |
| 31 | 0.3 | 0.009 | 72 | 62 | 0 | `SELECT a."SessionId", a."BarSeq", a."PublishedAtUtc", a."UnverifiedReason", a."Verified" FROM adaptive_bar_publications AS a WHERE a."SessionId" = $1 …` |
| 1 | 0.1 | 0.142 | 62 | 3 | 0 | `SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."E…` |
| 2 | 0.1 | 0.046 | 68 | 9 | 0 | `SELECT a."BarSeq", a."Digests" FROM adaptive_strike_attestation AS a WHERE a."SessionId" = $1 AND a."MetricsVersion" = $2 AND a."BarSeq" <= $3` |
| 1 | 0.1 | 0.090 | 62 | 2 | 0 | `SELECT a."Id", a."BarSeq", a."BookStateChanges", a."GrossOfi", a."InvalidBookEvents", a."InvalidBookSeconds", a."MetricsVersion", a."MicroDevChange", …` |
| 1 | 0.0 | 0.029 | 62 | 10 | 0 | `SELECT a."BarSeq", a."CenterStrike", a."BandAvailable" FROM adaptive_option_band_bars AS a WHERE a."SessionId" = $1 AND a."BarSeq" >= $2 AND a."BarSeq…` |
| 2 | 0.0 | 0.005 | 0 | 4 | 0 | `SELECT a."BarSeq" FROM adaptive_projection_health AS a WHERE a."SessionId" = $1 AND a."Component" = $2 AND a."Version" = $3 AND a."BarSeq" = ANY ($4)` |
| 1 | 0.0 | 0.006 | 0 | 2 | 0 | `SELECT a."BarSeq", a."Version", a."Detail" FROM adaptive_projection_health AS a WHERE a."SessionId" = $1 AND a."Component" = $2 AND a."BarSeq" <= $3` |
| 1 | 0.0 | 0.006 | 0 | 2 | 0 | `SELECT a."Id", a."AskNotionalEventSum", a."AskNotionalTimeWeighted", a."BarSeconds", a."BarSeq", a."BidNotionalEventSum", a."BidNotionalTimeWeighted",…` |
| **133** | **3.9** | | 1430 | 375 | 0 | **all statements (14 distinct)** |


## 3. Live bars: completed publication -> visible score, and persistence acknowledgement

12 live bars. Publication committed (harness) -> score visible in the store, which includes the durable acknowledgement and the publication marker: p50 869 ms, p95 1104 ms, max 1104 ms (bounded by the 1 s poll interval; the Observer's `Updated` wake-up shortens it in production).
Persistence acknowledgement (computed -> durable, from the records' own stamps): n=12, p50 21.1 ms, p95 64.3 ms.
Origins of the bars published while the service was running (bars > 68): observed_live/- x39.
`store.View` read (what the page does): p99 0.0003 ms over 401 reads while the service was cycling.
Statements during the live phase. NOTE: the rows with ~900 calls are the harness's own Observer-recovery replays (AdvanceAsync, not the service); the service's own cost is the 12-call rows (one 40-bar window read per new bar).

| calls | total ms | mean ms | rows | blks hit | blks read | statement |
|---:|---:|---:|---:|---:|---:|---|
| 906 | 75.9 | 0.084 | 26760 | 8891 | 0 | `SELECT a."Id", a."ActivityPerSecond", a."BarSeq", a."DeltaChange", a."DeltaEnd", a."DeltaStart", a."EndAvailableAtUtc", a."EnrichedBuy", a."EnrichedDe…` |
| 12 | 43.3 | 3.609 | 9096 | 1217 | 0 | `SELECT a."Id", a."ActivityPerSecond", a."BarSeq", a."DeltaChange", a."DeltaEnd", a."DeltaStart", a."EndAvailableAtUtc", a."EnrichedBuy", a."EnrichedDe…` |
| 892 | 16.3 | 0.018 | 1784 | 4644 | 0 | `SELECT a."Id", a."BarSeq", a."CEActual", a."CEActualChange", a."CEExpected", a."CEExpectedChange", a."CEResidual", a."CEResidualPct", a."CenterStrike"…` |
| 906 | 15.0 | 0.017 | 892 | 4567 | 0 | `SELECT a."Id", a."BarCeQuantity", a."BarPeQuantity", a."BarSeq", a."CeActivityPerSecond", a."CeDeltaIv", a."CeIvEnd", a."CeIvStart", a."CeMicroDevTime…` |
| 892 | 14.9 | 0.017 | 1784 | 1784 | 0 | `SELECT a."Id", a."BandAvailable", a."BandOiClose", a."BandOiOpen", a."BandPremiumIndexClose", a."BandPremiumIndexOpen", a."BandRolled", a."BandStrikes…` |
| 892 | 13.4 | 0.015 | 784 | 4186 | 0 | `SELECT a."Id", a."Efficiency", a."ElapsedSeconds", a."EndAvailableAtUtc", a."EndBarSeq", a."EndPrice", a."EnrichedBuyVolume", a."EnrichedDelta", a."En…` |
| 906 | 13.3 | 0.015 | 892 | 3355 | 0 | `SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."E…` |
| 906 | 10.5 | 0.012 | 892 | 2372 | 0 | `SELECT a."Id", a."BarSeq", a."BookStateChanges", a."GrossOfi", a."InvalidBookEvents", a."InvalidBookSeconds", a."MetricsVersion", a."MicroDevChange", …` |
| **11576** | **270.9** | | 50922 | 50123 | 0 | **all statements (52 distinct)** |


## 4. Late-correction burst

20 consecutive stored bars were changed at once (bars 52-71); the service produced 117 new revisions (corrections) in **21898 ms** (waits up to RecheckSeconds=20 for the next recheck), process CPU 26859 ms, 113 statements, 3 ms DB time. No original line was rewritten (see journal check below).

| calls | total ms | mean ms | rows | blks hit | blks read | statement |
|---:|---:|---:|---:|---:|---:|---|
| 1 | 1.4 | 1.372 | 744 | 97 | 0 | `SELECT a."Id", a."ActivityPerSecond", a."BarSeq", a."DeltaChange", a."DeltaEnd", a."DeltaStart", a."EndAvailableAtUtc", a."EnrichedBuy", a."EnrichedDe…` |
| 20 | 0.6 | 0.029 | 200 | 100 | 0 | `SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."E…` |
| 20 | 0.5 | 0.025 | 20 | 40 | 0 | `SELECT a."Id", a."AtmRuleVersion", a."BaseBarVolume", a."BuildUtc", a."CreatedAtUtc", a."EstimatedFullDayVolume", a."EstimatorInputOpeningVolume", a."…` |
| 20 | 0.2 | 0.012 | 20 | 280 | 0 | `UPDATE adaptive_future_bars SET "Close" = $1 WHERE "Id" = $2` |
| 21 | 0.2 | 0.010 | 62 | 42 | 0 | `SELECT a."SessionId", a."BarSeq", a."PublishedAtUtc", a."UnverifiedReason", a."Verified" FROM adaptive_bar_publications AS a WHERE a."SessionId" = $1 …` |
| 20 | 0.2 | 0.010 | 20 | 20 | 0 | `SELECT a."Id", a."CurrentPartialBarStartedAtUtc", a."CurrentPartialBarVolume", a."LastCompletedBarSeq", a."LastError", a."LastHeartbeatUtc", a."LastPr…` |
| 1 | 0.1 | 0.147 | 62 | 5 | 0 | `SELECT a."Id", a."Ask", a."AskQty", a."BarPriceDisplacement", a."BarSeq", a."Bid", a."BidQty", a."BookImbalance", a."Close", a."DurationSeconds", a."E…` |
| 1 | 0.1 | 0.100 | 62 | 4 | 0 | `SELECT a."Id", a."BarSeq", a."BookStateChanges", a."GrossOfi", a."InvalidBookEvents", a."InvalidBookSeconds", a."MetricsVersion", a."MicroDevChange", …` |
| **113** | **3.5** | | 1334 | 623 | 0 | **all statements (15 distinct)** |

Reverting the same 20 bars produced 117 further revisions, settled after 20.0 s after the first recheck (RecheckSeconds=20).
[diag] mode=Running state=Interrupted message="" records=243 maxBar=81 persistence=Healthy/

## 5. Persistence failure and recovery

scores.jsonl was held exclusively for 36 s while the Observer kept publishing (published up to bar 142). Health state during the outage: **PersistenceFailure**; persistence state Failed (last error: IOException: The process cannot access the file 'C:\Users\user\AppData\Local\Claude-Data\claude_pzs8sxrjxfjjc\side-session-notes\local_884f3761-4220-40e9-aedf-67ce70e63a54\market-state-v1-evidence\closure\dbperf\perf-journal\2026-12-05\scores.jsonl' because it is being used by another process.); newest visible bar 81 (was 81); queue depth 3/4096.
Service-only DB activity during a 10 s quiet window of the outage: 170 statements, 92.2 ms DB time (it keeps polling, retries the held batch each cycle, and computes and publishes nothing new while it cannot persist).
After the lock was released the view reached bar 141 (published 142) in **2560 ms**; state Interrupted; records since the outage are labelled: observed_live/- x3, recovered/persistence_outage x177.
Journal after the run: 657 lines (was 477 before the outage), 657 distinct record ids, torn/unparseable lines 0, every record's `PersistedAtUtc` present: True.
Publication markers: 543; markers without a durable record: 0 (must be 0: nothing is published before it is durable).
