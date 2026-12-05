# research-staging: imported verbatim, NOT built

These sources come from the research stack `research/fixed-volume-13650` (tip e330145, which contains research-standalone-metrics, research-llm-market-state,
research/bar-size-v2 and research/bar-scale). They were validated against an older engine and **do not compile against the production baseline d035940**.
They are kept unmodified (except where noted) so nothing is lost; they are in no solution file and no test project, so they cannot affect the production build.

| Path | What it is | Why it is staged |
|---|---|---|
| `NiftySignal.Trading.Research`, `TradingResearchReport`, `TradingResearchCoverage`, `tests/Trading/Research`, `research-run.ps1`, `research-verify.ps1` | frozen standalone-metric matrix, causal aggregation, audit, independent verifier, straddle study | needs `TradingRun.BarObserver` (a tap in `NiftySignal.Trading.Adapters`) and the old string `VariantKey` API; production now has `VariantKey(StrategyId, VariantId)` |
| `DayCsvExport` (Fixed13650 export v1, confluence export and validation, `SealedSessionGuard.cs`) and `tests/DayCsvExportTests.cs` | one-day wide/long CSV export, confluence batches | needs `TranslatedBar.Band/Extras`, `BarExtras` and the translator `PackageCompleted` tap (production-file additions) and `NiftySignal.Trading.Llm` |
| `NiftySignal.Trading.Llm` | reduced to the data contracts DayCsvExport uses (`BarRecordV2`, `Bars`, `CoverageV2`, `Dataset`, `VolumeHistory`, `Json`); `Json.cs` and the csproj are new, the rest verbatim | the LLM runner and prompts need `ExternalDecisionEvent` in a modified `Trading.Core` and are not imported |
| `production-additions/BarExtras.cs`, `OpeningVolumeProjectionV2.cs` and `tests/` | the additive production-project files the above need | adding them changes `NiftySignal.Trading.Adapters` / `NiftySignal.AdaptiveObserver`, which production deploys: needs a separate owner-approved change |

Re-enabling DayCsvExport / Trading.Research is a reviewed work item: add the read-only tap (`TradingRun.BarObserver`, translator `PackageCompleted`, `BarExtras`) to
Adapters with a no-behaviour-change test, then port `VariantKey` use. Nothing here may be used with sealed sessions; `DayCsvExport/SealedSessionGuard.cs`
uses the old 2026-10-01 cutoff, superseded by ADR-004 (sealed from 2026-10-05); it must be moved onto `ResearchSessionRegistry` (manifest allowlist) before any use.
