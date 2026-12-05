---
name: nse-edge-discovery
description: Read-only, reproducible NSE NIFTY long-option edge discovery on verified Fixed13650 futures bars. Use for hypotheses, causal metrics, validation, position-occupancy research, and candidate review.
argument-hint: "[dataset/date range] [research objective]"
disable-model-invocation: true
---

# NSE edge discovery (workflow, not a signal generator)

This skill is a **procedure**. The rules live elsewhere and must not be copied here:

1. Read `docs/NSE_EDGE_DISCOVERY_MANDATE.md` completely (priority order §1, hard rules §2, occupancy §3, clock §4, workflow §8, report §9, stop rules §13.2, adopted provisions §16).
2. Read `docs/BACKTEST_RULES.md` (the 15 rules; Rule 8 is mandatory for executable studies).
3. Read `docs/METRIC_EVALUATION_PLAYBOOK.md`, the metric definitions in `docs/MARKET_SUMMARY_METRICS.md`, and the data contract in `docs/AGENT_FEED.md` for any feature you use.
4. Read the research manifest and `bar_event_meta` files named in mandate §16.9 (ask the owner for their location if absent).

If the mandate file is missing, stop and say so. If anything below conflicts with the mandate, the mandate wins.

`$ARGUMENTS` = dataset/date range and research objective. If no range is given, use only the **Development** partition of mandate §16.1.

## Standing limits

- Read-only. No source, strategy JSON, database, VM, broker, migration, commit, push or deploy action. No new scratch database. No ad-hoc SQL against production tables; use read-only local queries only through approved commands.
- Never read intermediate or forward partition outcomes while generating or tuning hypotheses (mandate §16.1). Never call a consumed session "unseen".
- `agent-v1` / agent-feed values are completed-bar values with **per-bar selected strikes**. They are not a continuous exact-contract history and cannot price fills. Fills and exits need tick-level, exact-token quotes.
- Sibling and zero-duration bars of one source event are not independent evidence. Use the event metadata; report results with and without event-dominated windows.
- An unverified observation is unavailable, not zero. No synthetic fills.
- Do not change a bar clock, formula or Rule 8 band. Labeled comparative experiments need owner approval.

## Stages

Run in order. Each stage ends with a short written result; stop at any STOP condition and report it instead of improvising.

| Stage | Input | Permitted actions | Result | STOP when |
|---|---|---|---|---|
| AUDIT | manifest, source SHA, `Fixed13650` version, dataset range | check manifest eligibility, builder version, causal `AvailableAt`, exact tokens, coverage, partition labels | audit note with excluded sessions and why | a required tool or manifest is missing; bars are not verified `Fixed13650`; the range touches a non-Development partition |
| HYPOTHESIZE | audit note, mandate §16.7 | propose 5–10 economically interpretable mechanisms with expected sign, horizon, control and falsification criterion | hypothesis list | a hypothesis cannot be computed from trustworthy data, or is a replay of an old rule or a metric-combination search |
| REGISTER | hypothesis list | append to the approved hypothesis ledger (see missing-tool rule) with dataset checksum and code SHA | frozen registration, test budget | no ledger tool exists; do not fake one |
| PREDICTION | registered hypotheses | deterministic forward-futures-response tests, matched controls, date-level resampling, event-dominance sensitivity | per-session effect sizes, intervals, multiple-testing context | any decision input needs future data; prediction fails controls |
| EXECUTION | surviving predictions | deterministic long CE/PE simulation: Rule 8 ₹100–₹150 ask, exact held token, strictly newer fresh quote, declared latency/slippage/costs, five-trade cap reported separately from natural frequency | trade attempts, rejects, unresolved items | no eligible contract or quote, unknown costs, or fills between sibling bars |
| HOLD/EXIT | executable entries | same-entry exit comparison first (Rule 14), then sequential simulation; closure by 15:10 | hold/exit study, union-time occupancy, MFE/MAE | exit would need an invented price or a forced hold |
| VALIDATE | frozen candidate | one pass on the designated validation partition only after freeze, plus an independent review of causality, ledger and reproducibility | validation verdict | partition already exposed; parameters changed after viewing; replay mismatch |
| REPORT | all artifacts | mandate §9 report, every attempted test including failures, one decision label | report with `REJECTED`, `INSUFFICIENT_EVIDENCE`, `RESEARCH_CANDIDATE`, `PAPER_VALIDATION_CANDIDATE` or `PROSPECTIVELY_VALIDATED`, or `NO EDGE ESTABLISHED` | none |

## Tools

Use existing deterministic research runners. If a needed capability does not exist, **stop and list the missing tool**; do not write a new one, hand-compute results, or ask an LLM to compute labels. The capability gap list is maintained in the adoption report to the owner (`inspect-dataset`, `inspect-metrics`, `register-hypothesis`, `evaluate-forward-response`, `simulate-long-options`, `review-robustness`, `render-research-report`).

## Behavior notes

- Expensive runs need the owner's explicit invocation of this skill; do not start one from another task.
- `NO EDGE ESTABLISHED` is a valid result. Never tune toward five trades or 300 occupancy minutes.
- Existing skills `metric-review` and `vm-deploy-check` are separate and unchanged.
