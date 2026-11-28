# Depth coverage and zero-duration bars

Status 2026-11-28 (owner approved). Supplements section "Top-5" of `MARKET_SUMMARY_METRICS.md`.

## Cause

Futures bars hold exactly 13,650 contracts. A trade larger than the room left in the current bar closes it and starts the next; if it also fills that one, several bars close at the same instant. Each follow-on bar starts and ends at that instant, so no depth message can belong to it. Under the every-bar rule for Depth L5 and MicroDev5 one such bar blanked every window containing it (and the Day window for the rest of the session). Seen on 2026-11-23: bars 184 and 185 both ended 05:45:26.6089890Z. The replay analysis report now prints the recorded ticks of every zero-duration bar.

## Rule

A bar is a **verified follow-on bar** only when all hold: duration 0; start equals end; the previous bar (N−1) exists and ended at the same instant; the bar's first and last source tick are one tick, equal to the previous bar's last source tick.

For the option Depth L5 Dir and MicroDev5 Dir of the three Total grids, a contract is not required to have an event in such a bar when its **attested row exists and is genuinely empty** (every event and diagnostic counter zero, no sum).

Unchanged:

* Bars with elapsed time keep the every-bar rule.
* A missing or withheld row, invalid books, repeats only, feed gaps, absent five-level depth or inconsistent sums exclude the contract, in zero-duration bars too.
* Events a zero-duration bar does carry are pooled once, like any bar's.
* No time weighting, no fabricated or zero-valued observation, no carry-forward. At least one required bar must remain.
* Bar construction, stored rows, OFI5 (needs a row in every bar, as before), Level-1 metrics and the futures depth windows are unchanged.

The coverage text of an affected cell ends with `· n zero-duration`.

## Audit of other aggregations

| Aggregation | Effect of an empty follow-on bar | Change |
|---|---|---|
| Option Depth L5 Dir, MicroDev5 Dir | blanked the window | corrected |
| Option OFI5 Dir | needs only a row; empty bar adds nothing | none |
| Option Level-1 MicroDev, OFI, flow, Greeks, OI | need a row, not an event; MicroDev is weighted by usable seconds (0) | none |
| Option activity rate | zero-duration bars add neither quantity nor time | none (no quantity is expected in them) |
| Futures Depth L5, OFI5, MicroDev5 | bar skipped, window keeps its value and reads `partial` | none |
| Paper strategies | read no Top-5 metric | none; decisions cannot differ |
