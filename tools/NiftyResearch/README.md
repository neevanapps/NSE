# NiftyResearch (research-only)

One cohesive Python utility for the `nse-edge-discovery` skill. It adds **no** orchestration service, schema, database table, bar builder or production
code. Canonical bars and metrics are the *outputs* of the production `ExactAdaptiveFuturesBarBuilder` / `AdaptiveObserverEngine` replay, preserved in
`D:\Projects\Research-data\nifty_research_v1` (override with `NIFTY_RESEARCH_HOME`). Requires Python 3 with numpy and pandas.

```powershell
python tools/NiftyResearch/nifty_research.py inspect-dataset
python tools/NiftyResearch/nifty_research.py inspect-metrics --search delta --registry
python tools/NiftyResearch/nifty_research.py init-cycle C01
python tools/NiftyResearch/nifty_research.py register path\to\hypothesis.json   # see hypothesis.template.json
python tools/NiftyResearch/nifty_research.py evaluate H-C01-01 [--reproduce]
python tools/NiftyResearch/nifty_research.py report
python -m unittest discover -s tools/NiftyResearch/tests -v
```

## Capabilities
1. **Partition-guarded dataset (`inspect-dataset`, `DevDataset`)** - serves only the 15 Development sessions listed in `dev/manifest_dev.json`: Fixed13650
   bars, availability times, ~683 verified production columns, per-bar source-event identity (`event_id`, `sibling_ordinal/count`, zero-duration,
   `w3/5/10_independent_events`, `max_event_share`, `dominated`), instrument identities, DTE, manifest/version, checksum verification.
   Any other date, malformed date or path escape raises `PartitionError` and is written to `ledger/access_audit.log`.
2. **Metric inspection (`inspect-metrics`)** - dataset-v2 metric dictionary (formula, units, window, scope, missing-value semantics, availability) joined with
   the production `MetricRegistry` export (284 metrics), mean missingness on Development, and the known-limitations list.
3. **Registration and ledger (`init-cycle`, `register`)** - JSON hypothesis (NiftyResearcher H-xxx fields): mechanism, metrics, causal formula, sign, horizons,
   baseline/controls, success and rejection criteria, permitted partition. Formulas are a restricted whitelisted DSL (no attributes, no negative shifts, constant
   windows 1-400) and every variant must pass a **truncation causality test** at registration. A hash-chained `ledger/hypotheses.jsonl` records the spec, dataset
   version, tool version, git ref and test-budget accounting. Specs cannot be edited (hash check); a change is a new hypothesis.
4. **Forward-response evaluation (`evaluate`, `report`)** - evaluates only a registered hypothesis, once. Label = futures close at the horizon end minus the open
   of the *next* bar (bar-count and elapsed-time horizons). Per-session statistic (r0 or signed move excess), session-level sign-flip p and bootstrap CI,
   sessions-same-sign, three event-handling views (all bars / excluding zero-duration and dominated windows / collapsed to one bar per source event), shift
   and cross-session placebos, time-of-day matched control, DTE-conditioned means, feature missingness, and Benjamini-Hochberg across the whole ledger.
   `evaluate --reproduce` recomputes and compares the output hash without consuming budget. Errors are recorded too. With n=15 sessions the sign-flip p has an
   exact floor of 2/2^15; pooled bar counts are labelled *not independent*.

## Isolation boundary (honest statement)
* Physical: sealed/intermediate/forward data live in `sealed/` and in dataset v2's four intermediate day directories; the tool never opens them.
* Tool: allowlisted dates from the Development manifest only, realpath-checked.
* Process: `proposed-permissions.json` lists Claude Code Read-deny rules for the sealed locations; apply to the agent's project settings.
* **Residual risk**: an agent with an unrestricted shell can still read any local file. These controls prevent accident and make misuse auditable; they are not a sandbox.

## What it deliberately does not do
No options P&L, no fills (see `contracts/TICK_QUOTE_SIMULATOR_CONTRACT.md`), no database, no VM or broker access, no production change, no unregistered sweeps.
