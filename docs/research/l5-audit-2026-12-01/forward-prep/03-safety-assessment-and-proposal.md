# Existing safety protection, and the smallest proposed correction (nothing implemented)

Paper trading only; no real money is at risk. The gaps below would matter for any real-money use.

## Assessment

| Control (source) | What it covers | What it does not cover |
|---|---|---|
| Market data older than 10 s blocks entries | Entries while silent | Lifts on the first new tick; says nothing about contaminated bars |
| Quote at most 2 s old for fills and exits | No fill on stale prices | Therefore no exit of any kind during silence |
| Observer processing lag over 5 s blocks entries; over 30 s requests protective exit | Observer falling behind ticks that are in the database | A silent feed has nothing waiting. Outage A's flatten came from late-flushed ticks (race) |
| Observer heartbeat / status | Observer stopped or degraded | Status is Live during a silent feed |
| 3 clean frames after a skipped or late bar | Missing bars | Feed gaps inside a bar; 10-bar windows need 10 |
| Dashboard health alerts | Stale Observer, silent Execution | Runs on the same machine: nothing alerts when the machine or all processes stop |

**Material gaps (verified on 1 Dec):** (G1) entries were taken on a bar containing an 80 s outage; (G2) windows containing outage bars became tradable again after 3 frames; (G3) open positions have no defined behaviour for a silent feed or a process stop.

## Proposal, in order of size

**C1 - Entry quarantine after a receive gap (smallest; addresses G1, G2).** In the Execution service, which already reads every relevant tick: note any pause in receipt times above a threshold; block entries until the longest strategy window (10 bars) starts after the first post-gap bar and after the bar receiving the catch-up. On start-up, rebuild the same marks from persisted ticks of the day (a restart must not clear them).
- Impact: Execution only; entries only; no schema, metric, Observer or Dashboard change. New block reason in the journal, so replay must record it with the input like other safety state.
- Cost: with a 5 s threshold, both days would have lost entry time after each gap event (6 on 30 Nov, 8 on 1 Dec), so the threshold and quarantine length are your decision and should be fixed from data-quality grounds, not from trade results.
- Tests: gap inside a bar; catch-up bar; restart during quarantine; replay reproduces the same blocks.

**C2 - Defined rule for open positions during silence (G3).** An owner decision, because it changes trading behaviour: for example, request a protective exit once market data is older than N seconds (it fills on the first fresh quote), and the same at start-up when a held position's data was interrupted. Today the 1 Dec outcome depended on a race.

**C3 - Host timed flush.** Flush the buffer when the interval elapses even without a new tick, so the last ticks before a silence are stored promptly. **Do not ship alone:** it removes the accidental late-tick flatten seen in outage A; pair it with C2.

**C4 - Outside-the-machine liveness alert** for the case where everything stops (operational, no code in the trading path).

Not proposed: reconstructing missed volume, repairing stored bars, or changing metric formulas. A stored per-bar "input gap" flag would make question 8 answerable but needs a schema change; the daily receive-gap file covers research without it.
