# Research tooling baseline (branch `research/market-state-scoring`)

Base: production release **d035940** (`master`). Built 2026-12-05 by selective import; no production file was changed except `AGENTS.md`, `CLAUDE.md`,
`docs/TRADING_ENGINE_PHASE1_CONTRACT.md` (documentation), `.gitignore`, `NiftySignal.slnx` and `NiftySignal.Tests.csproj` (one project each for the exporter).
No composite scoring is implemented. The candidate methods in the last section are research hypotheses, not approved trading rules.

## What is active (builds and is tested on d035940)
| Capability | Location | Status |
|---|---|---|
| Research dataset v2 (fixed 13,650 clock, dashboard-exact; `discover`, `freeze`, `export`), causal truncated-input replay checks, metric dictionary and coverage report | `tools/ResearchDatasetExport`, tests `NiftySignal.Tests/Research` (18 passing) | Release build 0 errors. Adapted: (see readiness report) (`Delta*/Vega*` of `AdaptiveOptionStrikeBarRow`, added by option-strike-v3 after the exporter's baseline) are declared "not exported"; every other unmapped property still fails the completeness check |
| Dataset v3 additions (Greeks columns, production depth5 replay, rolling windows 1/3/5/10/20, session metadata) and prospective session registry | `tools/ResearchDatasetExport` (`Depth5Tables`, `RollingWindows`, `SessionMetadataV3`, `ProspectiveSessionRegistry`, `RegistryCommands`), tests `NiftySignal.Tests/Research` (46 passing) | Additive to v2; no production source changed; synthetic-session parity only, real-session coverage unmeasured. See `DATASET_V3_METRIC_DICTIONARY.md`, `SESSION_REGISTRY.md` |
| Session eligibility guard for the exporter (deny by default) | `tools/ResearchDatasetExport/ResearchSessionRegistry.cs`, `NiftySignal.Tests/Research/SessionRegistryTests.cs` | Allowlist from the owner-approved research manifest (`NSE_RESEARCH_MANIFEST`, `nifty-research-dataset-manifest/1`, ADR-004); only its `development` partition is authorized; no sealed-date list is kept anywhere in this repository. See `SESSION_ELIGIBILITY_AND_EXPOSURE.md` |
| Edge-discovery mandate, skill, session eligibility and contamination rules | `docs/NSE_EDGE_DISCOVERY_MANDATE.md`, `.claude/skills/nse-edge-discovery`, `.agents/skills/nse-edge-discovery`, `AGENTS.md`, `CLAUDE.md` | Imported from the research-protected checkout's uncommitted files (backup `worktree-content/NSE.tar`); original untouched |
| NiftyResearch tooling (hypothesis template, guard, dev-tick extract, tick/quote simulator contract, python tests) | `tools/NiftyResearch` | Imported verbatim without `guard_decisions.log`. `guard/pretool_guard.py` denies sealed locations (harness-level control; ACLs are the second layer). `proposed-permissions.json` is a proposal only and was not applied |
| Level-5 availability audit: methodology, metric dictionary, terminology erratum, forward-prep (integrity report, metric-impact matrix, eligibility, daily export, methodology) | `docs/research/l5-audit-2026-12-01` | Source: `D:\NiftySignal\research\L5-audit\2026-12-01`; docs only |
| Level-5 scripts: read-only export SQL/PowerShell, replay against release assemblies, summarize/gaps (python), dataset builder, daily export | `tools/L5Audit` | Not in any solution; the two C# tools reference release assemblies through `$(DashboardRelease)` / `$(ObserverRelease)` as documented in the audit README. No raw ticks, derived CSVs, datasets or zips were imported |
| Research evidence and pre-registrations (standalone metrics, N=2 persistence, LLM market-state results) | `docs/research` | Negative findings retained |

## Staged, not built (see `research-staging/README.md`)
Trading.Research (frozen metric matrix, causal aggregation, verifier, straddle study), DayCsvExport (Fixed13650 v1, confluence export and validation, old sealed guard),
Trading.Llm data contracts and the two additive production files they need. Compatibility work required: `TradingRun.BarObserver` and translator taps in `Trading.Adapters`,
`VariantKey(StrategyId, VariantId)`, `TranslatedBar.Band/Extras`. These touch deployed assemblies and need a separate owner approval.

## Not imported on purpose
Raw ticks, generated datasets, `docs/evidence` exports (2.7 MB of run evidence), the 35 MB `vc-*` analysis CSVs, tick data of the reversal-research branches,
Clef experiment outputs, Graphify caches. All remain in the verified backup bundle and worktree archives (`C:\Users\user\NiftySignal-work\consolidation-20261205`, copy in `D:\repo-backups-20261205`).

## Candidate methods for the next phase (research only)
Five to eight futures and options metrics, each normalised on its own; historical Q90 and Tanh normalisation; DTE-specific calibration; equal-weight and
information-family-weighted aggregation; directional agreement and total pressure; rolling 1, 3, 5, 10 and 20-bar market states. Every candidate keeps the mandate rules:
`Fixed13650` clock, causal availability only, whole-date splits, sealed OOS untouched, Rule 8 for any executable simulation, multiple-testing control, negative results recorded.

## Open items
1. Sessions after 2026-11-23 (30 Nov, 1, 3, 4 Dec ...) are in no manifest and are therefore denied; see `SESSION_ELIGIBILITY_AND_EXPOSURE.md` for the approval and metadata needed. `docs/research/COMPOSITE_SCORE_READINESS.md` lists the exporter gaps.
2. `research-staging` re-enablement (above).
3. `CLAUDE.md` / `AGENTS.md` on master still carry the legacy 5-10 trades/day target; this branch carries the 2026-11-24 mandate text.
4. No genuine Level-5 dataset-preparation tool beyond `tools/L5Audit/forward-prep/dataset` exists in git; its inputs are the audit exports.
