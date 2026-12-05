# Level-5 availability and data-quality audit: 30 November and 1 December 2026

Written 1 December 2026. Inputs: the read-only export of 1 December (18:37 IST), the released assemblies of build `b2cfa740`, the release source and the service logs. No further database query, no production change, no service start or restart, no sealed data, no strategy simulation or optimisation.

## 1. Verdict

| Question | Answer |
|---|---|
| Are calculated Level-5 metrics stored? | **Yes**, futures and all 60 option contracts, every Fixed13650 bar of both sessions |
| Do they match a recalculation from raw ticks? | **Yes, exactly**: 0 mismatched cells, all attestation digests reproduced |
| Feasibility class | **A** - stored metrics are sufficient for bar-level research with the production definitions |
| Extra production recording needed (C)? | **No** |
| 30 November suitable for behavioural research? | **Yes, exploratory**, with bar exclusions (section 7) |
| 1 December suitable? | **Partly**: usable outside the two feed holes; not a complete session; it is the options' expiry day |
| Enough to validate any behaviour or edge? | **No.** Two sessions, one day to expiry and expiry day |

## 2. Session coverage

| | 30 Nov (session 70, build b2cfa74) | 1 Dec (session 72, build 491812b) |
|---|---|---|
| Fixed13650 bars (zero-duration) | 266 (14) | 268 (4) |
| Futures L5 rows / timed bars with Depth, MicroDev5, OFI5 | 266 / 252 of 252 | 268 / 264 of 264 |
| Option rows (60 contracts x bars) | 15,960 | 16,080 |
| Timed contract-bars with Depth L5 and MicroDev5 | 15,075 of 15,120 (99.70%) | 15,707 of 15,840 (99.16%) |
| Timed contract-bars with OFI5 | 15,045 (99.50%) | 15,655 (98.83%) |
| ATM-2..ATM+2 basket, timed contract-bars (OFI5 / MicroDev5 / Depth) | 99.75 / 99.83 / 99.83% | 99.77 / 99.81 / 99.81% |
| Bars without a close ATM (Total Options unavailable) | 13 | 5 |
| Close-ATM changes / distinct strikes (unavailable counted) | 31 / 8 | 51 / 7 |
| Attested option bars | 266 | 268 |
| Raw rows exported | 3,872,133 | 3,786,401 |

A second 30 November session row (id 71, `adaptive-v1`, historical seed) has no bars and no L5 rows. Research queries must select `ModelVersion = adaptive-fixed13650-v1`. In the exported manifest no other session has any depth5 row; sessions 1-69 are historical seeds without Level-5 data. Full list: `derived/session_availability_manifest.csv`.

## 3. Positive, negative, zero, unavailable

Stored per-bar values on bars with duration (`derived/value_classes.csv` also gives all-row counts). A zero-duration bar covers no time and is always unavailable; it is not zero.

| Session / group | Metric | Positive | Negative | Genuine zero | Unavailable |
|---|---|---|---|---|---|
| 30 Nov futures (252) | OFI5 | 192 | 59 | 1 | 0 |
| | MicroDev5 | 63 | 189 | 0 | 0 |
| | Depth L5 | 61 | 191 | 0 | 0 |
| 30 Nov options (15,120) | OFI5 | 7,472 | 7,564 | 9 | 75 |
| | MicroDev5 | 8,334 | 6,725 | 16 | 45 |
| | Depth L5 | 7,985 | 7,090 | 0 | 45 |
| 1 Dec futures (264) | OFI5 | 114 | 149 | 1 | 0 |
| | MicroDev5 | 153 | 111 | 0 | 0 |
| | Depth L5 | 151 | 113 | 0 | 0 |
| 1 Dec options (15,840) | OFI5 | 7,513 | 8,111 | 31 | 185 |
| | MicroDev5 | 10,474 | 5,219 | 14 | 133 |
| | Depth L5 | 9,613 | 6,094 | 0 | 133 |

Signs are counted, not interpreted; the sign conventions are not validated directional rules.

Invalid, stale and no-transition evidence (timed rows, `derived/coverage_manifest_detail.csv`):

| | 30 Nov futures / options | 1 Dec futures / options |
|---|---|---|
| Rows without any five-level snapshot | 0 / 45 | 0 / 54 |
| Rows without an OFI transition | 0 / 75 | 0 / 185 |
| Invalid snapshots | 0 / 0 | 0 / 1,654 |
| No-depth events | 0 / 0 | 5 / 300 |
| OFI baseline resets | 16 / 350 | 24 / 2,326 |
| Bar time stale (older than 5 s) | 0.03 / 0.07% | 1.93 / 2.21% |
| Bar time superseded (level 1 moved, deeper not yet refreshed) | 0.69 / 0.13% | 0.50 / 1.34% |

`FeedGapEvents` is 0 everywhere, including across the outages: nothing in the code produces that event. **A zero there says nothing about feed health.**

"Fresh book at close" is only about 12% for the future (about 99% for options). This is an effect of the bar boundary: a futures bar closes on a trade, which usually moves level 1 and supersedes the held book for a moment. The age of the last valid futures snapshot at close is 1.6 s median, 1.8 s at the 95th percentile.

## 4. What the broker actually delivers

From raw rows 09:15-15:30 (`derived/level_behaviour.csv`, `raw_row_classes.csv`, `snapshot_cadence.csv`).

- **All five levels are real.** On 30 November no level was empty. On 1 December empty deep levels occur mainly on call bids (up to 4.8% at level 5; puts up to 1.7%), consistent with far out-of-the-money contracts on expiry day. No priced level had zero quantity, so the "unreceived quantity stored as 0" path did not show up.
- **Deeper levels change about as often as level 1.** Price at level 5 changed between consecutive rows of a token in 12-26% of rows, comparable to or above level 1.
- **About half the rows change nothing in the book** (44-55%; trade or price-only messages). Roughly a quarter change only level 1 and a quarter only levels 2-5.
- **Level 1 and deeper levels never changed in the same row** (0.0% in every group). The tracker therefore forms a book only on a deeper-level change and withholds it after a level-1-only change.
- **Five-level refresh is periodic, about every 1.6 s** (future and ATM options: 10th percentile 1.60 s, median 1.61 s, 90th 1.80 s). Production OFI5, MicroDev5 and Depth L5 are therefore based on **sampled five-level books, not every order-book change**. About 88% of futures and 99.8-99.9% of option OFI5 transitions bridge an intervening level-1 change (within the 5 s limit). Describe findings as properties of this sampled feed.
- The raw rows contain many "non-monotone" mixed books (a newer level 1 with older depth). These are exactly the states the production rule refuses to use.
- Receive latency (receipt minus exchange second) is about 0.4 s median.

## 5. Reconstruction parity

Method: `scripts/replay` feeds every exported raw row through the released `FuturesDepth5Feed` (and its `AdaptiveDepthNormalizer`), `FuturesDepth5Tracker`, `OptionsDepth5Tracker`, the Observer's own `MapFutures/OptionsDepth5` row mapping and `OptionsDepth5Attestation.Digest`, using the stored bar boundaries and observation start. No formula is re-implemented.

| Check | 30 Nov | 1 Dec |
|---|---|---|
| Futures rows, all columns (sums, counts, coverage seconds) | 266 rows, 0 mismatches | 268, 0 |
| Option rows, all columns | 15,960, 0 | 16,080, 0 |
| Attestation digests: stored rows / replayed rows | 15,960 / 15,960 | 16,080 / 16,080 |
| Late or unknown-token events in replay | 0 | 0 |
| Window values, stored vs replayed (production calculator) | 15,375 checks, 0 | 15,855, 0 |

Both days match with the same calculation, as expected from the unchanged depth code between the two builds.

**Limit:** these are comparisons with stored rows and with the release calculator. No stored copy of on-screen Dashboard values was in the export, so the displayed numbers themselves were not compared. The 1 December Dashboard log shows depth cells unavailable on the first bars and available again at bar 3, with no later depth warning.

## 6. Rolling windows and Total Options

- 5, 10, 50, 100 and Day were computed with the release `DepthSummaryCalculator.Futures` / `.Direction` for every end bar, with the basket from the release `BasketResolver` around that bar's stored close ATM, for the Lower, ATM and Upper Total grids.
- 1 and 3 bars are **research windows** (production has none). They use the same calculator's Day row over the window's bars renumbered from 1. Applied to 5, 10, 50 and 100 this method reproduces the production rows exactly (21,120 checks, 0 mismatches).
- Pooling: event sums are added first, then the ratio is taken; CE and PE are pooled separately. Averaging per-bar futures Depth L5 ratios instead differs by a median of 0.01-0.07 and flips the sign in some windows (up to 28 of 259 in one case). Never average the percentages.
- The basket is resolved at the **end** bar's close ATM and applied to the whole window. This is known at decision time. A contract needs evidence in every bar of the window (verified zero-duration bars excepted), so long windows can use fewer than ten contracts.

Availability of ATM Total Options Depth L5 as a share of window positions (OFI5 and MicroDev5 had the same availability; `derived/rolling_availability.csv`):

| Window | 1 | 3 | 5 | 10 | 50 | 100 | Day |
|---|---|---|---|---|---|---|---|
| 30 Nov | 89.9% | 94.7% | 95.0% | 94.9% | 94.0% | 92.2% | 95.1% |
| 1 Dec | 96.6% | 98.1% | 98.1% | 98.1% | 97.7% | 97.0% | 98.1% |

Positions without a value in windows of 5 or more are the bars with no close ATM (spot tick older than 5 s). **"Available" is not "complete":** the Day window had all ten contracts at 0% of positions on 30 November (mean 7.2) and 69% on 1 December (mean 9.7). Always keep the contract counts with the value.

## 7. Session reliability

Receive gaps are stretches with no stored row (`derived/raw_gaps.csv`; bar effect in `derived/bar_gap_eligibility.csv`). I saw no sign that missing rows were backfilled.

**1 December - not a complete session**

| Gap (IST) | Length | Log evidence | Bar |
|---|---|---|---|
| 13:20:16 - 13:21:31 | 75 s | Host: three feed session failures, including "FlatTrade proxy transport failure: unreachable", a failed egress check, reconnect 13:21:31. Consistent with the reported TrueIP proxy issue. Execution requested a protective flatten for observer lag | 206 |
| 13:36:44 - 13:42:21 | 338 s | No Host log line between 13:36:33 and 13:42:19; Observer, Host and Execution all log a fresh start 13:42:08-13:42:21; Observer recovered from a checkpoint. **Cause not established** (the 13:36:30 egress check had passed) | 208 |
| Further gaps of 5-17 s | 12:50, 13:06, 14:04, 14:42, 14:59-15:00, 15:03, 15:04 | Some late-flush warnings; feed reconnects also logged at 13:57 and 14:21 (about 2 s). Cause of the others not established | see CSV |

**30 November - no long hole.** Six bars overlap gaps of 5-11.5 s (13:19, 13:49, 13:59, 14:19, 14:49, 15:25). The 14:19 gap triggered an Observer recovery ("spot tick arrived after its instant was already processed"), which resumed from a checkpoint.

**Production does not mark outage bars.** Bar 208 spans the 338 s hole yet has a normal futures and option value in its 1- and 5-bar windows (139 futures depth events against 1,008 for five bars). OFI5 is not bridged across the hole (the baseline resets), but the pooled values give no sign that most of the bar is missing. Whether the traded volume of the missing interval is represented in these bars was **not verified**.

**Research eligibility rule proposed** (fix before looking at outcomes):

1. Drop zero-duration bars as observations.
2. 1 December: drop bars 206 and 208, every rolling window containing them, and Day values from bar 206 onward (or label them as spanning a hole).
3. Run each result with and without the 5 s gap bars (30 Nov: 179, 191, 194, 200, 216, 250; 1 Dec: 197, 203, 222, 236, 240, 242) and windows containing them.
4. Drop Total Options positions without a close ATM; record contract counts.
5. Report the two sessions separately.

## 8. Why `adaptive_projection_health` is empty

The Observer writes a row there only when a stored sidecar row **disagrees** with its recalculation (for depth5, on re-verification after a restart; the bar is then withheld and an option attestation revoked). Zero rows for sessions 70 and 72 means no disagreement was recorded. The logs show no mismatch or sidecar write failure message in the searched lines, and both restarts resumed from checkpoints.

It does **not** attest to completeness or feed health, and bars before a checkpoint need not have been recalculated at restart. Eligibility rests here on the independent full replay (section 5) and the gap analysis (section 7). The empty table does not block research.

## 9. Decision-time availability

Option rows were attested a median 2.2 s after the bar's end (95th percentile 2.3 s; maximum 31 s on 30 November during recovery, 29 s on 1 December). Treat a bar's L5 values as known no earlier than about 2-3 s after its close, and later around restarts. `VerifiedAtUtc` can be rewritten by a later re-verification that changes the digest, so it is evidence of write time, not a permanent publication log. Futures depth rows carry no write timestamp.

## 10. Feasibility class

**A.** The stored per-bar sums and counts (futures and per contract), the attestation, the close ATM and the bar boundaries are enough to rebuild every production window and the Total Options values for any bar, without raw ticks.

Raw ticks (class B) are needed only for things the sidecars cannot express: other book definitions or freshness limits, within-bar timing, or independent re-verification. They exist for both days. No new production recording is required.

Gap detection is the one thing the stored metrics do not carry; it needs a small derived list from `ticks` (section 11).

## 11. Smallest reproducible daily research export (assessment only)

After the session close, one read-only pass; no live processing, no schema change, not wired into shutdown.

| Content | Source | Approx. size per day (CSV) |
|---|---|---|
| Session row (build, model version, universe, bar volume) | `adaptive_sessions` | 10 KB |
| Bars, close ATM | `adaptive_future_bars`, `adaptive_bar_close_atm` | 0.1 MB |
| L5 futures, options, attestation, health | four depth5/health tables | 4.5 MB |
| Activity Dir and other directional inputs | `adaptive_option_strike_bars`, supplemental tables | estimated 5-10 MB (not exported here) |
| Receive gaps over 5 s | one window query on `ticks` for the day's future token and the spot token | under 5 KB |
| Paper decisions and trades | `niftysignal_trading` (`pev2` tables) | not assessed: column layout not reviewed |
| Operational events, build identities | service logs, filtered to warnings, errors, start and build lines | under 1 MB |

- **Database load:** the L5 part is about 16,600 rows from indexed session lookups, run once after close. The 1 December export of two days of raw ticks is not part of the daily export.
- **CPU and memory in production:** none added.
- **Verification:** run the digest and window checks offline. A full raw replay takes under 20 s per day here, so spot-check it on chosen days by exporting that day's raw ticks (about 740 MB).
- **Draft script:** `scripts/daily-export.sql` covers the adaptive tables and the gap list. **It has not been run.** Test it by hand before relying on it.
- **Retention, for the owner:** the export manifest shows the tick database at 3.2 GB for about 9.3 million rows and I found no tick deletion in the code. At roughly 3.8 million exported rows a day, disk use needs watching.

## 12. Limitations and disclosures

- Two sessions only; one with 1 day to expiry, one on expiry day.
- Replay uses the stored raw rows; it cannot reveal messages the feed never delivered or the collector never stored.
- Replay uses the `b2cfa740` assemblies for both days (1 December ran `491812b`; no depth calculation or storage file differs, and the results match exactly).
- Dashboard on-screen values were not compared.
- Causes of several gaps are not established.
- During the earlier code review one command to list deployed binaries and services was blocked by auto mode and not retried; protected local settings files were not read; one 8 September index row was printed while checking a history file's columns.
- Terminology: see `phase-3-terminology-erratum.md`.

## 13. Recommendation

Use both sessions for **genuine Level-5 behavioural research of an exploratory, descriptive kind**, from the stored metrics, under the eligibility rules above: 30 November as the cleaner session, 1 December separately, outside its holes, labelled as expiry day. Do not tune thresholds, select signals or claim an edge from them. Before any confirmatory study, freeze the definitions and eligibility rules and accumulate more complete sessions, including several non-expiry days.

No production enhancement is recommended now. If one is considered later, the useful small one is a stored per-bar longest-receive-gap value so outage bars are marked at source; the same fact can be derived offline today.
