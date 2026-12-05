# LLM market-state discovery run, 2026-10-09: completion report (reduced-input market-state replay)

**Discovery experiment on Development data, one day, one model, one prompt version, one complete run and one replay. Reduced-input replay: the model saw only the metrics the reconstructed pipeline carries (no enriched flow, efficiency, urgency, OFI, basis or OI), so this is NOT a test of the complete A-E hypothesis. It does not validate anything and shows no edge.** Pre-registration: `LLM_MARKET_STATE_PREREGISTRATION.md`. Raw artifacts (git-ignored, local): `artifacts/llm/2026-10-09/{dataset,run}`.

Branch `research-llm-market-state`; run at commit `06fa677` (clean tree); run configuration sha256 `41de07451e07a2dc...` pinned by `freeze`; system prompt sha256 `162dc8ab8d684164...`, schema sha256 `959990be9e3f4e81...`, dataset freeze fingerprint `ced3e2fcba07fde6...`, `appsettings.json` sha256 `e0854cbbce855bd3...` (the local secrets file is never hashed or recorded). Model `qwen-3.8-27b`, temperature 0, seed 20261009, reasoning `low`, completion cap 8,000 (the first smoke test at 2,000 truncated every realistic answer; the cap was raised on a technical decision from token counts only), strict JSON schema.

## 1. Input coverage
Dataset: 148 completed bars, 123 ready (09:30 onward), 25 pre-signal; every required metric present on 100 % of ready bars; 0 quarantined rows; maximum gap between bars 989 s; band re-centred on 19 ready bars; no basket change. The bars the run derived equal the exported bars (digest match).

## 2. Implementation correctness (separate from findings)
- **Saved-response replay: identical.** Same execution digest `62f2f134...`, same trade ledger digest `09810c89...`, same net P&L (-12,012.89), 107 responses served, 0 API calls, 0 request mismatches.
- 107 decisions delivered into the engine at their response instants: 107 applied, 0 rejected, 0 superseded (a bar never completed strictly inside a response window: latencies were mostly about 2 s and the closest bars were 5 s apart). Actions were consistent with the real state throughout: `wait` only when flat (53), `hold` and `exit` only with a position open (36 / 9), `enter_*` only when flat (9); the engine therefore never had to reject.
- Every entry filled exactly 1.0 s after its response (the simulator's latency), every exit order was created at its response and closed 1 to 4 s later; no position unresolved; all exits were model exits (none by compulsory liquidation, the last at about 14:34 IST).
- Independent check of the evidence references (separate from the validator): 855 evidence items, 0 unknown bar ids, 0 cited values different from the supplied ones, 0 citations of null fields. This verifies the cited **numbers** only; it says nothing about whether the model's interpretive notes are right.
- Tests: full suite 1955/1955, including causality, supersession, state-changed rejection, budgeting, retry, failure with liquidation, replay, ordering and secret-handling tests.

## 3. Operational feasibility
- 107 requests, 107 successes, 108 attempts (one HTTP 429 `queue_exceeded` "high traffic", retried and succeeded), 0 invalid outputs, 0 truncations (finish `stop` in all 107).
- Tokens: prompt 645,113 (125,952 cached; budgeted as uncached), completion 205,765 (reasoning tokens mean 1,221, max 2,077; completion mean 1,923, max 2,857), total 850,878, mean 7,952 per request; far inside the limits (a peak of a few requests per minute against 360; simulated quota delay 0). Inference cost: not computed (no prices configured); tokens above.
- Simulated decision latency (ms): p50 2,247, p90 3,905, p99 15,749, max 27,223 (r0064; r0040 15,749; 6 requests over 5 s). Wall time of the run about 7 minutes including 88 s of artificial pacing, which is not trading delay.
- **Accounting limitation found:** the single 429 (r0024, 1.2 s of attempt plus backoff) was a server-side capacity message, not our account quota, but the rule classifies every 429 as quota wait and excludes it from the simulated latency, so that one decision's latency is understated by about 1.2 s. It affected one entry (r0024 CE 22500). **Corrected afterwards by an offline replay under latency-v2 (`LLM_MARKET_STATE_TIMING_CORRECTION.md`): r0024 +1,197 ms, fill price, quantity and P&L unchanged; the original run files are preserved.**
- Memory: the bounded hypothesis memory was truncated in 2 responses.

## 4. Trading findings (descriptive; one day; no tuning)
- Assessments: enter_ce 7, enter_pe 2, exit 9, hold 36, wait 53. Direction bullish 52 / bearish 31 / neutral 24; regime range 41, trend 36, exhaustion 15, reversal 10, uncertain 5; phase none 65, E 13, C 12, D 11, B 5, A 1. Between consecutive assessments the direction changed 28 times, the regime 37 and the action 33 (the regime label moved on about a third of the assessments, i.e. the hypothesis was not very stable). Every response used 7 to 8 evidence items.
- 9 trades, all closed: 3 winners, 6 losers; gross **-10,318.75**, costs **1,694.14**, net **-12,012.89**; maximum drawdown of cumulative closed net **25,726.49** (peak after the first trade). The first trade (CE 22450, entry r0005, exit r0016, 512 s, 650 units) made +13,713.60 net; the other eight made -25,726.49 together. CE trades net -3,727.67, PE trades -8,285.22.
- Holding time: median 456 s, mean 910 s, range 132 to 3,885 s. Mean MFE per unit +10.49, mean MAE -9.53 (bid-based, from entry to exit). Three entries were partial fills (260, 65 and 130 of 650 units); the other six filled 650.
- Frequency: 9 entries in the day, inside the project's intended band, but this was not tuned.

## 5. What this does and does not show
It shows that the pipeline works end to end: the model can maintain a bounded hypothesis, return schema-valid decisions every bar, cite supplied data accurately, and drive the existing simulator causally and reproducibly at an operationally trivial token and latency cost. It shows nothing about profitability: one day, nine trades, the sign of the result carried by one trade, a model run on a reduced input set, and all settings fixed beforehand. Nothing was re-run or revised; the experiment stops here.
