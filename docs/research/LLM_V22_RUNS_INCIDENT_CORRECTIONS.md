# Corrections to the V2.2 incident note

The original run artifacts (`artifacts/llm/2026-10-09-v22/run-a/*`, `run-b-ABORTED-HTTP402/*`) and their sanitized copies in `docs/evidence/llm-2026-10-09-v22-incident/` are **unchanged**, byte for byte. Only the explanatory note `LLM_V22_RUNS_INCIDENT.md` was corrected; this file records what was wrong.

| # | Statement in the note as first written | Correct statement | Evidence |
|---|---|---|---|
| 1 | Trade 3 "was never reviewed again" after r0058. | **r0058 entered trade 3** (accepted `enter_ce`, fill 05:49:30 UTC). **r0059 then issued an accepted `hold`** (response 05:49:38 UTC), which the engine applied (`Held`). r0059 was the last review; r0060 (05:51 UTC, bar b85) was the first HTTP 402. The trade was closed by the compulsory `SessionLiquidation` at 09:35 UTC with no further model review. | `run-a/inference.jsonl` records r0058 (`EntryEpisodeStarted`), r0059 (`Held`), r0060 (`failed`, `http_402`). |
| 2 | "8 evidence-reference errors". | Eight **evidence-field diagnostic errors** in two responses (r0030: `unknown field 'low'`; r0049: 7 items such as `unknown field 'r_eff / r_seff'`). They are counted for the report, are **distinct from level-provenance rejection**, and do not make a response invalid: both responses were **accepted**. There were 0 provenance rejections. | `evidenceErrors` / `acceptance` of r0030 and r0049 in `inference.jsonl`. |

Evidence-validation policy was not changed.
