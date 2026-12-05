# Metric impact matrix

"Gap bar" = the bar containing the silence (206; 208). "Catch-up bar" = the bar receiving the first data afterwards (206 for outage A; 208 for futures remainder and 209 for futures and all options in outage B). Behaviour is from source code unless marked verified. Research verdict applies to the primary clean set.

| Family | Mechanism across a gap | Gap bar | Catch-up bar | Windows containing them | Verdict |
|---|---|---|---|---|---|
| Futures volume (13,650) | Cumulative-volume jump on first tick, split across bars | Observed trades only (208), or mixed with the lump (206) | Includes lump or remainder | Quantity conserved (verified 30 Nov); timing wrong | Exclude; completeness over outage not established |
| Futures OHLC | Only received prices | High/low may miss the path; open and close are real ticks | Open is the post-gap price (209) | Endpoint change real; path not | Exclude from path measures |
| Strict direction (futures) | Lump compared with the **pre-gap** quote | 206: unknown 5,135 of 13,650 (verified count; link to the lump is inference) | Lump side unreliable | Contaminated | Exclude |
| Enriched direction | Same, then tick-rule fallback: an unclassifiable lump gets a side | Direction may be assigned to unseen trades | Same | Contaminated | Exclude |
| Option Strict / Enriched dir | Same, per contract | 208: no catch-up (verified timing), so under-counted | 209 holds all contracts' lumps | Contaminated | Exclude |
| Activity (quantity / duration) | Duration includes silence; quantity moves between bars | 206: rate over an incomplete tape. 208: option quantity missing, duration 570 s: **biased low** | 209: **biased high** | Contaminated even if the total is complete across 208+209 | Exclude |
| Level-1 OFI (futures, options) | Differences consecutive valid books **with no age limit** | One synthetic transition across the gap (206) | 209: one synthetic transition per contract | Contaminated | Exclude |
| Level-1 MicroDev / TOB (time-weighted) | Last book carried forward with no freshness limit | Stale book weighted 19% (206) / 59% (208) of the bar; "usable seconds" counts it | Short stale head | Contaminated | Exclude |
| OFI5 | Never differences books more than 5 s apart; baseline resets | Genuine transitions, observed part only | Genuine after reset | Partial coverage, no stale carry | Exclude from primary; candidate "partial" later |
| Depth L5, MicroDev5 | Mean of genuine snapshot events | Observed part only; fewer events (ATM-basket option events in bar 208: about 2.5 per second of bar, against about 6 in bars 205, 207 and 209 to 211, verified) | Genuine | Partial coverage | Exclude from primary; candidate "partial" later |
| Greek Delta / IV / Vega change | Per-contract change between two boundary values needing a quote at most 5 s old | 206 boundaries had live data. 208 end: option quotes 337 s old, so values are expected unavailable (code; 1 Dec strike rows not exported) | 209 start likewise; production could not even form the band centre for 209 (verified log) | Day baseline unaffected if set earlier; change over the window spans unseen movement | Exclude |
| OI change | Boundary values | Endpoint difference real if both quotes fresh | Same | Spans unseen interval | Exclude |
| Decision basket (band centre, chosen at bar start) | Needs fresh option quotes at the start boundary | normal | 209: no centre, bar not evaluated | - | - |
| Day values | Cumulative | from the gap onward | - | All later Day rows | Exclude Day from bar 206 (and from 197 in the strict clean set, first short gap) |

Short gaps (5 to 17 s) act through the same mechanisms at smaller size. Level-1 families carry a stale book for that long; OFI5 resets; others are barely distinguishable but unmeasured. They are kept as a separate subset, not mixed into the clean set.
