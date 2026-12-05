# Recommended methodology for Level-5 behavioural research (to be reviewed and frozen)

Two sessions, both degraded, one an expiry day: **description and measurement only**. No edge verdict, no thresholds, no strategy.

1. **Freeze first.** Record dataset hashes, eligibility rules (04), metric list, windows, horizons and tables in a dated protocol before any outcome is joined. Later changes are new versions, reported alongside the old.
2. **Unit and timing.** Observation = completed bar; information time = `available_ist`; any forward measure starts at the first quote or bar open after it. State the strategy basket and close-ATM basket separately; primary = strategy basket.
3. **Sessions.** 30 Nov and 1 Dec separate; expiry never pooled with non-expiry by default. Clean set primary; short-gap set shown only as a sensitivity. New sessions enter by export grade before anyone looks at their outcomes.
4. **Dependence.** Rolling windows overlap and bars are serially correlated: report non-overlapping subsets or block resampling by session; the number of sessions, not bars, limits any claim.
5. **Stage 1, no outcomes:** distributions, coverage, autocorrelation, time of day, expiry difference, relation among Depth L5, OFI5, MicroDev5, their Level-1 counterparts, Activity, Strict/Enriched and Delta direction (redundancy before relevance). Account for five-level refresh of about 1.6 s and Level-1-superseded bridging.
6. **Stage 2, only after approval:** association with censored forward futures movement, with a placebo for level-dependent features (earlier research found level bias about -0.4), multiple-testing correction over every cell examined, and per-session sign consistency. Option-premium outcomes and any simulation are a later, separately approved stage.
7. **Minimum before any verdict:** a pre-declared number of complete non-expiry sessions (suggest at least 20, with expiry sessions counted apart), plus sealed sessions kept untouched.
8. **Before more data is collected:** decide on the safety corrections (03), run the daily export after each close, and fetch the 1 Dec export to measure the post-outage volume jumps and recover 1 Dec option families.
