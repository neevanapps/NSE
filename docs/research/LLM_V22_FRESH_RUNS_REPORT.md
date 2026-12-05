# LLM V2.2 fresh runs A and B — report and comparison (2026-10-09, Development data)

**Result in one line: Run A completed; Run B was interrupted by a second HTTP 402 at r0100 (14:19:39 IST) and is an INCOMPLETE experiment. Both runs' saved responses replay identically offline. Repeatability can be assessed only partially, and nothing here shows an edge.**
October 9 is heavily examined Development data. No replacement attempt was started (authorisation covered these two attempts only).

## 1. Build, configuration and verification

| Item | Value |
|---|---|
| Fix commit (terminal API failure) | `4461ad8` — first HTTP 402/`payment_required`: no further API call in that run, failed request id + bar + market time recorded, deterministic simulator runs to the session horizon with no further model decisions (existing cancellation and compulsory liquidation apply), `experiment-status.json` = `incomplete` / failure handling, `HALT.json` written beside the run directories (later runs refuse to start until it is removed), **exit code 8**. Transient-error retry handling, evidence-validation policy, prompt, schema, model settings, trading rules and metrics unchanged. Five focused tests (402 detection vs transient errors; no API call after the 402; failure recorded; simulator reaches liquidation with no unresolved position; status file, HALT file and non-zero exit; complete run exits 0 with no HALT). |
| Build used for both runs | **`4461ad8bf1f257f1cff22cb88a5b315fc0849ad2`**, detached clean worktree `D:\Projects\NSE-phase1-runbuild2` (tree clean), fresh `bin/obj`; `dotnet test` there: **2002 / 2002 passed**. `LlmMarketState.dll` sha256 `b39c41f096ebc295a273f17a6524f226a350f3ad2c8334cdf91b3754773e2675`; `NiftySignal.Trading.Llm.dll` sha256 `e32060c9be73b2a0c9823bf4dda605dce47d10fe7d30c7ec74a71686c4abcae2`. Each run's `run-meta.json` records both assembly hashes and `terminalFailurePolicy = http402-stop-v1`. |
| Later commit (report label only) | `01715cf` — the generated `report.md` of a V2.1/V2.2 run carried the V1 heading “reduced-input market-state replay … (no enriched flow, efficiency …)”, which is false for V2.2. Label-only fix (plus one test; 89/89 in the Llm suite); it is **not** in the build that produced the runs, and the saved `report.md` files were deliberately left as generated — **disregard that heading in them**. |
| Frozen configuration | `run-config.json` sha256 `effdb3de9a75d84c1d98b7ce3a1c331379bca3bbef872eb09770492912249c93` — **byte-identical** to the interrupted attempt's file and identical in both run directories, so no configuration-version change was needed (the build identity is recorded in `run-meta.json`, not in the config). Prompt `llm-market-state-v2.2` sha256 `521ed7fca5ce5139…`, schema sha256 `567b0090e3954b54…` (system-prompt and schema files byte-identical), model `qwen-3.8-27b`, temperature 0, seed 20261009, reasoning low, max completion 8000, strict schema, 20-bar window, `AssessmentHorizonMinutes = 15` (an assessment horizon, not a holding period or timed exit), timing `latency-v2`, budget 400 requests / 5,000,000 tokens per run, dataset `artifacts/llm/2026-10-09-v2/dataset` (immutable, hash-verified at open). No separate smoke call was made. |
| Run directories | New: `artifacts/llm/2026-10-09-v22b/run-a`, `…/run-b` (git-ignored). The interrupted attempt (`artifacts/llm/2026-10-09-v22/…`) is untouched and excluded from all comparisons. |
| Credentials | Read from the ignored local config; not printed, copied or committed (committed evidence checked for key/connection patterns: none). |

## 2. Run status

| | Run A | Run B |
|---|---|---|
| Experiment status | **complete** (exit 0, no HALT) | **incomplete** (exit 8, `HALT.json` written) |
| Requests / answered | 109 / 109 | 100 / 99 (r0100 → HTTP 402) |
| Terminal failure | — | `payment_required` at **r0100, bar b125, 14:19:39.1 IST**; no further call; bars b126–b134 never assessed by B (A assessed them) |
| Offline replay of its own saved responses | **identical** (execution digest, trade ledger, P&L; 109 responses, no API call) | **identical** (100 responses) — pipeline reproducibility only |
| Wall time (UTC) | 14:11:13–14:32:51 | 14:33:27–14:53:14 |

Run B's last ≈45 minutes (14:19–15:05 IST) had no model decisions: its trade 6 (opened 12:56 IST) was carried to the compulsory 15:05 liquidation. That is failure handling, not model behaviour, and Run B's totals are **not a whole-day model result**.

## 3. Per-run results (full tables in `docs/evidence/llm-2026-10-09-v22b/comparison.md`)

| | Run A (complete) | Run B (INCOMPLETE) |
|---|---|---|
| Accepted / invalid / provenance-rejected / failed / superseded / engine-rejected actions | 105 / 3 / 1 / 0 / 0 / 0 | 96 / 2 / 1 / 1 / 0 / 0 |
| Evidence-field errors (diagnostic; the responses were still accepted) | 9 in 4 responses | 4 in 4 responses |
| Other factual inconsistencies | 1 | 1 |
| Reasons for non-accepted responses | r0026 summary 513 chars (>500); r0032 prior_invalidation `met` with no standing hypothesis; r0052 **provenance**: level “Range floor” cited as the low of b73 = 22554, actual 22546; r0079 summary 502 chars. All four intended `wait`. | r0027 level name 41 chars (>40) — intended **`enter_ce` suppressed**; r0031 same identity error as A's r0032; r0068 **provenance**: level “b91-b92 consolidation” cited as the low of b91 = 22545, actual 22544 — intended **`enter_pe` suppressed**; r0100 HTTP 402. |
| Trades | 5 (two partial entries) | 6 (two partial entries) |
| Gross / costs / **net** | 13,305.50 / 886.02 / **12,419.48** | 15,551.25 / 1,132.74 / **14,418.51** |
| Closed-equity max drawdown (closed trades only; **excludes unrealised intra-trade losses**) | 16,651.84 | 14,529.90 |
| Best trade / net excluding it | +29,071.32 / **−16,651.84** | +28,461.50 / **−14,042.99** |
| Revisions/replace/invalidate while the recorded invalidation was “not met” | 40 | 30 |
| Latency ms (nearest rank, latency-v2) p50 / p90 / max | 3,206 / 4,143 / 8,424 | 2,914 / 4,071 / 10,084 |
| Retries / tokens (prompt incl. cached / cached / completion) | 0 / 2,348,027 / 673,792 / 291,316 | 0 / 2,128,849 / 1,345,536 / 267,280 |
| API cost | not computed (no verified prices configured) | same |

Trade-level detail (contracts, quantities, partial fills, UTC entry/exit, exit reasons, gross/costs/net, MFE/MAE per unit, entry/exit decision ids) is in `comparison.md` and each run's `trades.jsonl`. Both runs' trade 1 is the same CE 22400 entry at 09:30:08 (r0001): Run A exited at r0025 (+29,071.32), Run B at r0022, about 3.5 minutes earlier (+28,461.50). Run B's trade 6 (CE 22500, 65 units) closed by `SessionLiquidation`.

## 4. Comparison of A and B

- **Common ground:** B assessed 100 bars, all also assessed by A; A assessed 9 more (b126–b134). Both had an accepted assessment on 92 of the 100.
- **Agreement on those 92 bars:** direction **74/92 (80.4 %)**, action **77/92 (83.7 %)**.
- **The only identical-input observation is r0001:** the request payload for bar b26 was byte-identical in both runs and the model's raw response was byte-identical (temperature 0, fixed seed). Latency then differed (4.53 s vs 4.22 s), which moved the engine-stamped memory creation time (09:30:07.9 vs 09:30:07.6) and the position entry time/`held_s` by ~0.3 s, so **from r0002 on the payloads differed**: of the 100 common bars only b26 had an identical payload. Every difference after that is therefore **not** identical-input model variation; the payload differences were first timestamps only, later also memory, recent-response and position content.
- **First divergences (all after payloads had already differed):** first raw-response difference b27 (same direction/action, different wording); first difference in (direction, regime, action) b46; **first action divergence b47** (A `hold`, B `exit`, i.e. Run B left trade 1 about 3.5 minutes earlier); engine position first differs at b48; standing hypothesis (id/direction/setup) first differs at b51. Payload differences by block over the common bars: memory only 29, memory+position 34, memory+recent 15, memory+recent+position 21.
- **Latency/supersession:** no response was superseded in either run; the assessed-bar sets are identical up to b125, so latency did not change which bars were assessed; it changed engine timestamps and fill times, which changed later prompts.
- **Suppressed actions changed B's path:** B's two non-accepted responses at r0027 (`enter_ce`) and r0068 (`enter_pe`) were intended entries that were suppressed by the length bound and by level provenance. A had no such suppressed entry or exit. The downstream effect of those suppressions is unknown.
- **Against corrected V1 and V2 (different configurations; V2 predates the provenance and prompt changes):**

| Run | Trades | Net | Closed-equity DD | Best trade | Net excluding best |
|---|---|---|---|---|---|
| V1 corrected-latency | 9 | −12,012.89 | 25,726.49 | 13,713.60 | −25,726.49 |
| V2 (`d1bee23`) | 6 | −1,492.34 | 30,344.01 | 28,851.67 | −30,344.01 |
| V2.2 Run A (complete) | 5 | +12,419.48 | 16,651.84 | 29,071.32 | −16,651.84 |
| V2.2 Run B (incomplete) | 6 | +14,418.51 | 14,529.90 | 28,461.50 | −14,042.99 |

## 5. Assessment of behavioural stability

- With **identical input the model reproduced its output exactly** (one observation, r0001). That is the clean part of the evidence.
- Beyond r0001 the runs never saw identical inputs, because sub-second latency differences change engine-stamped times in memory and position; so the experiment measures the sensitivity of a closed-loop system (memory + positions) to tiny timing noise, not pure model sampling noise. In that sense the two runs agree on direction on ~80 % and on action on ~84 % of common bars, but their action sequences split at b47 and their positions, memories and trade lists diverged afterwards (5 vs 6 trades, different exits and holding times, different suppressed responses).
- Both profitable totals come from the same first trade (entry at the first signal bar, ≈ +29k); **excluding it, each run is negative (−16.7k and −14.0k, as were V1 and V2)**. Two runs on one heavily examined day cannot separate skill from the day's shape. Run B's total also includes ≈45 minutes of unmanaged carry caused by the interruption.
- Output-format discipline remains a source of lost responses: of the 7 answered responses that were not accepted, 5 were length/identity-rule violations and 2 were level-provenance rejections; in Run B two of them (one of each kind) suppressed intended entries.
- No edge is declared. This day is Development data; there is no out-of-sample evidence here.

## 6. Files

- Sanitized evidence: `docs/evidence/llm-2026-10-09-v22b/` — `comparison.md`, `compare_runs.py`, per run (`run-a`, `run-b`): `run-config.json`/`.sha256`, `run-summary.json`, `trades.jsonl`, `experiment-status.json`, `replay-verification.json`, `run-meta.json`, `report.md` (heading note in §1), `assessments.jsonl`; plus `HALT.json` and the freeze, run and replay logs.
- Incident record for the earlier attempt and its corrections: `LLM_V22_RUNS_INCIDENT.md`, `LLM_V22_RUNS_INCIDENT_CORRECTIONS.md`.
- Local, git-ignored raw artifacts: `artifacts/llm/2026-10-09-v22b/`.
- Not integrated: the mark-to-market tool (`MtmCommand.cs` and its `Program.cs` lines remain uncommitted WIP, as do the b99 export folder and two `.zip` files that are not mine). CP6.2 remains paused. Original V1/V2 evidence untouched.
- To obtain a complete second run, the HTTP 402 (account quota/credit) must be resolved and, because the rules here forbid automatic replacement attempts, you would need to authorise another run; `HALT.json` must also be removed deliberately first.
