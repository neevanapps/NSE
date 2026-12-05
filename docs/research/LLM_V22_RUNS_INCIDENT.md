# LLM V2.2 fresh runs — stopped by HTTP 402 (billing), no valid comparison yet

> Corrections to this note are listed in `LLM_V22_RUNS_INCIDENT_CORRECTIONS.md`. The original run artifacts and their sanitized copies were not edited.

**Status: the two authorised fresh runs could NOT be completed. The API returned `HTTP 402 payment_required` ("Payment required to access this resource. Visit your billing tab.", `param: quota`) from request r0060 of Run A onward. Run A is therefore a half-day run, Run B never obtained a single response. No comparison of repeatability is possible and none is reported. Nothing was selected or discarded on P&L.**
Neither run, nor the numbers below, say anything about an edge.

## 1. What was done before inference (all passed)

| Step | Result |
|---|---|
| Corrections | A: the relative-flow sentence replaced by the supplied wording. B: prompt now says `session.open_id` (payload key); `session.high.id`, `session.low.id`, `session.or.hi.id`, `session.or.lo.id` verified against the payload by a new test. C: lengths recomputed — final V2.2 system prompt 23,786 chars = **+39.9 % vs V2** (17,003) and **+30.6 % vs V2.1** (18,218) (the supplied 39.2 % / 29.9 % were for the earlier 23,668-char wording). `AssessmentHorizonMinutes = 15`, an assessment horizon only. |
| Only intended wording changed | Diff of the old and new V2.2 system prompt: exactly the two sentences; user message, parameters and schema byte-identical (`docs/evidence/llm-prompt-v2.2-review/`). |
| Fresh-binary verification | A detached `git worktree` at the commit (`D:\Projects\NSE-phase1-runbuild`, tree clean), full `dotnet test`: **1997 / 1997 passed**. It also reproduced the reviewed NOT-SENT b99 request **byte for byte** (request sha256 `ac8fe135…`). |
| Defects found by the fresh checkout, fixed in scope | Two tests failed on a CRLF checkout (the V2 raw prompt literal takes the checkout's line endings): the test hash helper now normalises CRLF→LF (`5701b9c`, repaired in `14f24c0` — my first version had written a literal newline into a string and did not compile). The tool's baseline pin check failed for the same reason: it now compares the LF-normalised text (`1a2d7c4`). No prompt, schema, metric or trading semantic was touched. |
| Build identity | **Commit `1a2d7c4311f4830495b6ed6b8c5f551befa28265`**, clean detached worktree. `LlmMarketState.dll` sha256 `8ce7502024fc4aae640de2433b42ffd8734a08f5a65bf3a448c1a97078fde844`; `NiftySignal.Trading.Llm.dll` sha256 `082d9a8fde10b2dab5f3894295dc192c54290ed82ae266432e59fe848437f983`. The runs were executed with that binary; settings, secrets and artifacts come from the main checkout via `--config-dir` (the local secrets file is never copied or hashed). |
| Technical smoke | 3 requests (technical only, frozen V1 inference settings, flat state): all valid, none truncated, prompt 20.3–21.5k tokens, completion 4.0–4.8k; the new schema (V2.1 `ref_id`/`ref`) was accepted by the API. Disclosure: this is a small extra paid call set. The freeze command requires it and an earlier instruction allowed a smoke test whenever the schema changed (V2 → V2.1 was never exercised live). |
| Freeze | `run-config.json` sha256 **`effdb3de9a75d84c1d98b7ce3a1c331379bca3bbef872eb09770492912249c93`**, byte-identical in both run directories; system prompt sha256 `521ed7fca5ce513962baf74ef48472776a332ccb3cc7cf567280be17f5a6de2e`; schema sha256 `567b0090e3954b54c631cc4abb37f48950b8ab752fc7b00137d197a0acded718`; model `qwen-3.8-27b`, temperature 0, seed 20261009, reasoning low, max completion 8000, strict schema; 20-bar window; timing `latency-v2`; budget 400 requests / 5,000,000 tokens per run; dataset `artifacts/llm/2026-10-09-v2/dataset` (immutable, hash-verified at open); simulator and session rules unchanged. |

## 2. What happened in the runs

**Run A** (`artifacts/llm/2026-10-09-v22/run-a`, started 13:28 UTC): 110 requests in the saved record. Requests r0001–r0059 (bars b26–b84) were answered: **54 accepted, 5 invalid** (r0024, r0025: `summary` 550/530 characters over the 500 limit; r0031–r0033: wrong `prior_invalidation` while no hypothesis was standing). **r0060–r0110 (bars b85–b135) all failed with HTTP 402**, i.e. 51 of 110 requests (each failed on its first attempt; 402 is not retried). 0 provenance rejections, 0 superseded, 0 rejected actions among the answered requests. Eight evidence-field errors were counted in two responses (r0030: 1, r0049: 7; unknown or combined field names such as `r_eff / r_seff`). They are diagnostics, distinct from level-provenance rejection, and do not block a response: both responses were accepted. 0 other inconsistencies. Tokens of the 59 answered requests: prompt 1,265,294 (356,352 cached), completion 159,069. API cost: not computed (no verified prices configured).
Engine result with the missing half: 3 trades, gross 26,559.00, costs 742.48, net 25,816.52, max closed-equity drawdown 10,754.38 (closed trades only; excludes unrealised intra-trade losses). Trade 1 CE 22400, 650 units, +36,570.91, exit by model at r0030; trade 2 PE 22500, 520 units (partial entry), −6,079.77, exit by model at r0041; **trade 3 CE 22550, 650 units, was entered by decision r0058 (accepted `enter_ce`, filled 05:49:30 UTC); r0059 (accepted `hold`, response 05:49:38 UTC) was its only review; the model was unavailable from r0060 and the trade, −4,674.61, was closed by the compulsory `SessionLiquidation` at 09:35 UTC.** That trade, and the whole second half of the day, is not model behaviour. The offline replay of Run A's saved responses was identical (execution digest, trade ledger and P&L). This only confirms the engine is deterministic given those responses; it does not repair the run.

**Run B** (`run-b-ABORTED-HTTP402`): started immediately after Run A, got HTTP 402 on r0001, r0002 and r0003 and was **stopped by me** after the third failure (it could only have produced a day of failures). Its directory was renamed so it cannot be mistaken for a run; it contains no inference record.

I did not retry, change any setting, wait/poll for billing, or start any third run.

## 3. Consequences for the requested comparison

- **Run A is not a valid full-day experiment** (infrastructure failure, not a result), and **Run B does not exist**. A first-response comparison is impossible: Run B has no response.
- Run A's first 59 answered requests are real fresh responses and are kept as evidence, but they cannot be compared with V1/V2 by whole-day P&L, because trade 3 was left unmanaged and everything after 11:21 IST had no model input.
- Account state is outside my access: the 402 is a billing/quota condition on the API account (`param: quota`). Note that the effective limits in the run-config are request/token rate limits and do not model account credit.

## 4. Decision needed

1. Restore API credit/billing (a full day costs about 2.4–3.1 M tokens per run by the smoke estimate).
2. Confirm whether the two authorised runs should now be run again from scratch — **two new, separate run directories** (the tool refuses to reuse a directory that already holds an inference run), same frozen configuration and the same binary (`1a2d7c4`), as originally specified. This is a repeat of the authorised experiment because the first attempt hit an infrastructure failure unrelated to P&L; I will not do it without your explicit go-ahead since it is additional paid usage beyond the "two runs" I was authorised for.
3. Optional: tell me if Run A's partial result should be reported alongside the final comparison as a labelled, invalid partial run (my default: yes, labelled, and not used in any comparison).

## 5. State left behind

- Branch `research-llm-market-state` at `1a2d7c4` (+ this document and `docs/evidence/llm-2026-10-09-v22-incident/` once committed). Uncommitted, unrelated: `MtmCommand.cs` and its `Program.cs` lines, the b99 export folder, `docs/evidence/llm-prompt-v2.2-review.zip` (not mine).
- Clean worktree for re-running with the same binary: `D:\Projects\NSE-phase1-runbuild` (HEAD `1a2d7c4`). Local run artifacts (git-ignored): `artifacts/llm/2026-10-09-v22/` (`run-a`, `run-b-ABORTED-HTTP402`, `logs`).
- Original V1/V2 evidence untouched.
