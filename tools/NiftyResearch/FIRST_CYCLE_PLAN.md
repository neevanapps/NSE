# First autonomous cycle - prediction-only, Development partition (bounded plan)

**Invocation (to be run only after owner approval of this implementation):**

```
/nse-edge-discovery Development partition (15 sessions, nifty_research_v1), cycle C01: formulate 5-10 independent hypotheses on the research areas in tools/NiftyResearch/FIRST_CYCLE_PLAN.md, register each with tools/NiftyResearch/nifty_research.py, evaluate PREDICTION stage only, report. Stop after REPORT; NO EDGE ESTABLISHED is an acceptable result.
```

## Scope
Underlying-direction prediction on Fixed13650 futures bars only. Research areas (the agent chooses mechanisms, formulas, variants and horizons itself, and
must justify them economically before looking at outcomes; no thresholds are prescribed here):
futures buying/selling pressure; persistence and decay of pressure; price response to order flow; absorption; liquidity imbalance; market-state
continuation and invalidation; reversal vs temporary counterflow.

## Bounds
* Partition: Development only. Intermediate, Forward and the five restricted sessions are not read. No evaluation on any other partition.
* Budget: `init-cycle C01` defaults - at most 10 hypotheses and 100 declared tests (hypotheses x variants x horizons). Exceeding it is refused by the tool.
* Order: HYPOTHESIZE -> REGISTER (all hypotheses before the first evaluation) -> PREDICTION -> REPORT. No EXECUTION/HOLD/EXIT/VALIDATE stage: the tick-quote
  simulator does not exist.
* No options P&L, no strike/premium optimisation, no occupancy or five-trade logic, no tuning after seeing results, no re-registration of a failed idea under a new
  name without disclosing the lineage in the new `economic_mechanism`.
* Required report: every registered hypothesis including failures, ledger-wide BH result, per-session results, placebo/negative-control and event-dominance
  views, DTE-conditioned means, missingness, honest n=15 uncertainty, and the label `NO EDGE ESTABLISHED` or `RESEARCH_CANDIDATE` (never "edge").
* A candidate is a *prediction-stage screen survivor only*; it needs the later registered validation, executable simulation and owner approval before any claim.

## Pre-flight checklist
1. `python -m unittest discover -s tools/NiftyResearch/tests` passes.
2. `inspect-dataset` shows 15 dates, `checksums.bad` empty.
3. `init-cycle C01` has been run (ledger empty of hypotheses).
4. `proposed-permissions.json` deny rules applied to the agent session.
