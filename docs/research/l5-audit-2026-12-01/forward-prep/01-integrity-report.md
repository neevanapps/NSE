# Feed-interruption and data-integrity report: 30 November and 1 December 2026

Labels: **Verified** = seen in exported data, logs or recalculation. **Code** = read in production source, not exercised on these interruptions. **Inference** / **Not established** = as stated. All times IST. No database query, no production change.

Versions: all services b2cfa740 on 30 Nov; on 1 Dec Host and Observer 491812b, Execution f7a6956. Execution protection code is identical in d035940 (diff of f7a6956..d035940 touches only shutdown behaviour there).

## The two outages of 1 December

| | Outage A (bar 206) | Outage B (bar 208) |
|---|---|---|
| Last tick before, all tokens | 13:20:16.272 | 13:36:43.991 |
| Last futures tick before | 13:20:11.640 | 13:36:43.452 |
| First tick after | 13:21:31.845 | 13:42:21.320 |
| Futures silence | 80.2 s | 337.9 s |
| Bar | 206: 13:16:40.696 to 13:23:48.000 (427 s) | 208: 13:32:51.266 to 13:42:21.322 (570 s) |
| Share of the bar without data | 19% | 59% |
| Nature (verified from logs) | Feed/network: feed session failed 13:20:36.9, "proxy transport failure: unreachable" 13:21:04, egress check unavailable 13:21:23, WebSocket error 13:21:27, connected 13:21:31.7 | **All four local services stopped writing**, then started again (see question 10). Not shown to be a feed fault |
| Bars affected | 206 | 208 **and 209** |

**New exclusion: bar 209.** The first futures tick after outage B closed bar 208 and its remainder opened bar 209 (shared source tick 308852024, verified). All 60 option contracts delivered their first post-gap tick 1 to 85 ms **after** bar 208 closed (verified from the depth export), so every option catch-up falls in bar 209. Outage A needs no extra bar: its futures and option catch-up is inside bar 206 and bar 207 shares no tick with it.

## Short receive gaps (over 5 s, 09:15 to 15:30)

- 30 Nov: bars 179 (5.1 s), 191 (5.6), 194 (5.1), 200 (10.1), 216 (5.7), 250 (11.5), plus 201, which receives the first data after the bar-200 gap.
- 1 Dec: bars 197 (5.6 s), 203 (9.6), 222 (8.2), 236 (7.3), 240 (7.5), 242 (17.3), plus 223, which receives the first data after the bar-222 gap.
- No feed failure was logged for them in the audit's log search; the Host reported late tick flushes. Their cause is not established.

## 1. Does cumulative exchange volume capture trades made while disconnected?

- **Code:** traded quantity = current cumulative volume minus the running maximum. A jump after a gap is therefore counted in full, on the first tick received.
- **Verified (30 Nov):** for all 258 bars whose closing tick is in the export, bar n closes exactly on the tick at which cumulative futures volume since the first tick crosses n x 13,650. No volume is created or lost by the bar builder. Jumps on the first tick after the six futures gaps were 65, 650, 0, 0, 455 and 0.
- **Not established:** that the exchange field includes every trade of an outage of 75 to 338 s. It is the broker's day total by meaning, but the 1 Dec export has no volume column, so the post-outage jumps were not measured. Running the daily export for 2026-12-01 produces `future_ticks.csv`, which settles the size of both jumps (not whether the broker omitted trades, which needs an exchange-side day total).
- Even if the quantity is complete, the **price path, trade count, timing and aggressor side** of the missed trades are lost and cannot be reconstructed.

## 2. How does the Fixed13650 builder treat the jump?

**Code:** the whole jump is one event. It fills the open bar up to 13,650; any remainder opens the next bar, and a remainder above 13,650 would create further zero-duration bars, all at the one post-gap price and time. **Verified:** neither outage produced a zero-duration bar, so each jump was smaller than the open bar's remaining capacity plus 13,650. Bar boundaries after an outage therefore sit on a mixture of observed and caught-up volume.

## 3. Effect by metric family

See [02-metric-impact-matrix.md](02-metric-impact-matrix.md). In short: five-level metrics stay genuine but cover only the observed part of the bar; Level-1 time-weighted values carry the pre-gap book across the whole silence; tape-based direction assigns the caught-up volume using a stale quote; Greek endpoints are unavailable where quotes were stale at a boundary.

## 4. Did health mechanisms identify the interruptions?

| Mechanism | Outage A | Outage B | Short gaps |
|---|---|---|---|
| Host ingestion | Yes, but 20 s after silence began (socket failure) | No: the process was not running | No gap detection; only "late tick flush" afterwards |
| Observer | Status stayed Live; a "slow poll" warning after reconnect. No gap mark on the bar | Nothing during; rebuild after restart | None |
| Execution | Entry block "processing is behind" at 13:20:16, then a protective flatten at 13:21:32, **after** reconnect | Nothing during (stopped) | Not a gap detector |
| Dashboard | No health transition found in the log | Reported stale Observer and silent Execution at 13:42:06, **after its own restart** | None found |
| Stored data | No field marks the bar | No field marks the bar | No field |

**Code:** a Host buffer is flushed only when a further tick arrives (there is no timer), so the last ticks before a silence are committed after it ends. Verified for outage A: 12 ticks received at about 13:20:16 were committed 75.6 s later.

## 5. Were entries and open positions protected during the interruptions?

**Entries.** Code: market data older than 10 s blocks entries. No decision can be taken without a completed bar, and no bar completed inside either silence.

**Open positions: not protected.** Exits need a quote at most 2 s old, so no stop, target or protective exit could fill while no ticks arrived, and stale market data does not request an exit.

- Outage A: six positions were open. All six were exited at 13:21:33.7 on post-gap quotes by "observer processing lag reached the protective limit of 30 s". **Inference from code and timestamps:** this fired because the 75-s-old buffered ticks were committed at 13:21:31.8 and Execution read them before the Observer had processed them. That is a race, not a designed outage protection.
- Outage B: two positions (TOTAL_ACTIVITY_5_10 and its AVG5 variant, 130 each of contract 47900) were open with nothing running from 13:36:43 until about 13:42:27 (Dashboard FTL line, verified). No protective exit was requested after restart.

## 6. Does protection stay on after reconnection until windows are clean?

**No.** Verified in the logs and ledger:

- Outage A: bar 206 closed at 13:23:48. Both TOTAL_ACTIVITY strategies placed entries at 13:23:50.5, filled 13:23:51.3 (contract 47900 at 111.15, 130 each). Their 5- and 10-bar windows contained the outage bar. These are the positions then caught by outage B.
- Outage B: entries were blocked on bar 208 (processing lag, run too short), bar 209 could not be assembled ("no centre strike for this bar") and was skipped, bars 210 and 211 were blocked (sequence gap, run too short, 3 frames). From bar 212 entries were allowed although 10-bar windows contained bars 208/209 until bar 218.
- The 3-frame rule is triggered by skipped or late **bars**, not by feed gaps. Entries on both dates also used 10-bar windows containing short gaps (see `paper_events.csv` against `bars.csv`).

## 7. Do incomplete bars keep contributing to rolling 5, 10, 50, 100 and Day values?

**Yes (verified).** The calculators treat every stored bar as complete; coverage is reported FULL for windows containing bars 206 to 209. Day values contain them for the rest of the session.

## 8. Can incomplete bars be identified afterwards from the production data model?

**Not from the metric tables.** `FeedGapEvents` has no producer, `adaptive_projection_health` was empty, bar duration does not separate outages from quiet bars (bar 207, 543 s, is clean), and attestation certifies row integrity, not input completeness. The paper ledger records skipped frames, not feed gaps. Identification needs raw tick receipt times (or service logs), which is why the daily export writes a receive-gap file each day.

## 9. Are bars 206 and 208 invalid for all directional metrics?

For behavioural research: **exclude 206, 208 and 209 from every directional family**, and every window that contains one of them. Some families are technically less damaged (five-level event means, price endpoints of bar 206), but they describe a selected part of the interval, and no completeness rule exists to say how much is enough. Families may be re-admitted only by a rule frozen before outcomes are looked at.

## 10. Why did the services start again around 13:42?

**Verified:** last writes at 13:36:32 (Host, Dashboard logs), 13:36:43 (Execution last report, last tick) and 13:36:44 (Observer heartbeat); no shutdown message from any service; starts in sequence Dashboard 13:42:04-06, Observer 13:42:08, Host 13:42:15, feed connected 13:42:21.2, Execution 13:42:21.6. The Observer recovered from checkpoint 638 and was Live at 13:42:49. Same builds as before.

**Inference:** the services ended together and abruptly (machine restart, power or sleep event, or a forced stop), then were started by one launch sequence. **Cause not established**: the logs do not say. Reading the Windows System log was refused by the automatic permission check, so it was not done. You can run:

```powershell
Get-WinEvent -FilterHashtable @{LogName='System'; StartTime='2026-12-01 13:30'; EndTime='2026-12-01 13:45'} | Sort-Object TimeCreated | Format-Table TimeCreated, Id, ProviderName, Message -Wrap
```
