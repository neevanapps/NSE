# Review of the 2026-10-09 LLM market-state run (existing artifacts only; no API call, no re-run, prompt unchanged)

Reduced-input replay, discovery data, one day. Nothing here validates a rule. All figures were read from `artifacts/llm/2026-10-09/{dataset,run}` (git-ignored); the original run files are untouched.

## 1. r0024 latency reconciliation (full-precision journal values)
Bar b49 completed at 04:21:07.2161900 UTC (09:51:07 IST) = request instant. Recorded response instant 04:21:09.8431900 = request + 2,627 ms.

| Component | Value | Counted in the simulated latency? |
|---|---|---|
| Attempt 1 (wall 07:34:43.6325707) | HTTP 429 `queue_exceeded`, "We're experiencing high traffic right now", `param: queue`, no Retry-After; **337.5094 ms** | No (classified as quota wait) |
| Backoff before attempt 2 (our policy: no Retry-After, jittered) | **859.4285 ms** (measured gap between attempts 872.5 ms) | No (follows a 429) |
| Attempt 2 (wall 07:34:44.8425522) | HTTP 200; **2,626.6537 ms** | Yes |
| Simulated quota delay at the original cadence | 0 ms | - |
| Wall pacing | 0 ms | No (artificial) |

`simulatedLatencyMs` = 2,626.6537 -> response = request + round(2,626.65) = +2,627 ms. `rateLimitWaitMs` = 337.5094 + 859.4285 = **1,196.9379 ms** (excluded). Wall time actually spent = 3,823.6 ms. The journal (`inference-live.jsonl`) and `inference.jsonl` hold identical attempt records and request hash.

**Defect (small, real):** the response headers of attempt 2 show the account quota nearly untouched (449 of 450 requests/min left, 130,920 of 150,000 tokens/min left). The 429 was the provider's capacity queue, not our account limit, and would have occurred (and delayed an answer) in live operation. Classifying every 429 as "quota wait" therefore understated this one decision's latency by **1,196.9 ms**. 106 of 107 requests made a single attempt and are unaffected.
**Required correction (not applied):** classify a 429 as quota wait only when it is an account rate limit (a rate-limit error code or exhausted `x-ratelimit-remaining-*`/`Retry-After`); a capacity / `queue_exceeded` / 5xx / transport failure counts fully (attempt + backoff). Applied to this run it would move r0024's response to 04:21:11.040 and its intent/fill 1.197 s later (fill at 04:21:12.04). From the stored quotes (token 44612, ask 124.65 from 04:21:10.660 until 04:21:12.255; displayed ask size 1,365 units) the fill price would stay **124.65 for 650 units**, so I expect no P&L change; the next bar (b50) is 2 min later, so no supersession and an unchanged r0025 request. This estimate is by hand from the quotes; confirming it needs a deterministic offline replay with the corrected accounting, which I have not run. Original evidence stays as recorded.
Also seen: the headers expose **hourly** limits (27,000 requests, 9,000,000 tokens per hour) that were not in the supplied account limits and are not modelled by the pacer; usage (850,878 tokens in about 7 minutes) is far below them.

## 2. Why 8,000 completion tokens; smoke results; usage; cost
`freeze` did not choose 8,000: it read the cap from `appsettings.json` (changed from 2,000 to 8,000 on the owner's decision after the first smoke test) and only validated the smoke results.
- Smoke 1 (cap 2,000, reasoning low): all three realistic requests ended `finish_reason length`; reasoning tokens 1,485 / 1,876 / 2,000 (completion 2,000 each); content 1,912 / 412 / 0 characters, i.e. cut-off or no JSON. Probes (all six parameter forms) were accepted.
- Smoke 2 (cap 8,000, same settings): completion 2,186 / 3,022 / 2,004 (reasoning 1,485 / 2,322 / 1,305), all `stop`, all schema-valid. Smoke token totals: 21,855 and 23,648 tokens.
- Full run: completion mean 1,923, p50 1,901, p90 2,311, max 2,857 (**35.7 % of the cap**); reasoning mean 1,221, max 2,077; all 107 `stop`. In hindsight a cap near 4,000 would also have sufficed on this day; 8,000 was never binding and cost nothing extra (billing is by tokens used). It affects only worst-case reservations.
- Tokens: prompt 645,113 (125,952 cached; budgeted as uncached), completion 205,765, total 850,878 (about 7,952 per request; plus about 45.5 k in the two smoke runs).
- **Inference cost: not computed** (no prices configured). Cost in USD = 0.645113 x (input USD per million) + 0.205765 x (output USD per million) for the run; the two smoke runs add 0.031691 x input + 0.013812 x output (31,691 prompt and 13,812 completion tokens). Cached tokens would need a separate price if one applies. Supply the two prices and I will fill it in.

## 3. Dataset coverage, metrics, replay horizon
- Source rows 2,389,699 (all 40 option contracts plus the future), 09:15:00.063 to **15:34:59.957 IST**, 0 quarantined (1,184,580 were translated; the remainder are the normaliser's payload duplicates, not itemised in `coverage.json`). Opening coverage 15/15 minutes; opening volume 657,865; base bar volume 26,000 contracts; anchor centre 22,400 (5 CE + 5 PE); weekly expiry 2026-10-13 (not an expiry day).
- 148 completed bars (b1 09:15:12 ... b148 15:34:48): 25 before the 09:30 signal start (no residuals by design), 123 ready, 148 valid. All eight required metrics (roll_ratio, roll_ret_bps, ce/pe/dir/str residuals, call/put band ratios) are present on **100 %** of the 123 ready bars; no null field on any ready bar. Band re-centred on 19 ready bars; no basket change. Bar duration median 103 s (min 3.2 s, max 989 s); gaps over 300 s: 15, the longest 13:13:13 -> 13:29:42 (989 s) and 13:29:42 -> 13:40:35 (653 s).
- Not supplied (listed in every request): enriched flow, rolling efficiency, urgency / volume per second, OFI / book imbalance / microprice, basis, open interest and its change, adaptive state label (option positions do not exist at all). Most exist in the live observer but are not carried by the reconstructed pipeline.
- Horizon: the engine ran to the session end 15:35, covering entry close 15:00, the 15:05 liquidation start and the 15:10 final close; bars b133-b148 (15:00:39 onward) were marked `after_cutoff` (flat after 15:00). **The compulsory close was not exercised on the real day**: the model was flat from 14:34 (last exit) onward, so no liquidation order was ever needed. That path is covered only by the synthetic-session tests.

## 4. The nine trades (token = instrument token; expiry 2026-10-13; requested 650 units; entry/exit times IST; the exit reason is `StrategyExit` for all nine)
| # | Contract | Qty filled | Entry fill | Exit fills | Hold s | Gross | Costs | Net | MFE / MAE per unit |
|---|---|---|---|---|---|---|---|---|---|
| 1 | CE 22450 (44608) | 650 | 09:34:11.913 @ 113.15 | 09:42:41.695 130 @ 134.15; 09:42:43.695 520 @ 134.75 | 512 | +13,962.00 | 248.40 | **+13,713.60** | +25.20 (22.3 %) / -1.70 |
| 2 | CE 22500 (44612) | 650 | 09:51:10.843 @ 124.65 | 09:53:22.077 455 @ 114.30; 09:53:23.077 195 @ 116.95 | 132 | -6,210.75 | 227.37 | -6,438.12 | 0 / -13.55 (-10.9 %) |
| 3 | PE 22450 (44611) | **260** | 10:00:54.407 @ 119.45 | 10:09:31.842 65 @ 107.05; 10:09:33.842 65 @ 106.75; 10:09:34.842 130 @ 106.30 | 520 | -3,341.00 | 114.43 | -3,455.43 | +2.45 / -13.70 |
| 4 | CE 22500 (44612) | 650 | 10:23:37.225 @ 128.65 | 10:31:08.616 650 @ 131.15 | 451 | +1,625.00 | 248.58 | +1,376.42 | +14.05 / -3.95 |
| 5 | CE 22550 (44614) | 650 | 11:19:28.864 @ 119.10 | 11:27:04.804 650 @ 112.60 | 456 | -4,225.00 | 222.63 | -4,447.63 | +6.40 / -6.50 |
| 6 | PE 22500 (44613) | 650 | 12:02:51.813 @ 135.55 | 12:05:40.844 650 @ 128.50 | 169 | -4,582.50 | 247.29 | -4,829.79 | +4.70 / -9.05 |
| 7 | CE 22500 (44612) | 650 | 12:09:41.366 @ 128.85 | 12:17:03.811 260 @ 117.50; 12:17:04.811 390 @ 117.65 | 443 | -7,319.00 | 231.71 | -7,550.71 | +2.40 / -15.30 |
| 8 | CE 22500 (44612) | **65** | 12:56:12.354 @ 133.50 | 14:00:57.322 65 @ 145.10 | 3,885 | +754.00 | 69.22 | +684.78 | +21.50 / -13.05 |
| 9 | CE 22550 (44614) | **130** | 14:07:44.022 @ 127.15 | 14:34:42.273 130 @ 119.60 | 1,618 | -981.50 | 84.51 | -1,066.01 | +17.70 / -9.00 |

Totals: gross -10,318.75, costs 1,694.14, net -12,012.89; every gross figure re-derived from the fills (sell minus buy) and agrees. Each entry fill is exactly 1.0 s after its response; exit fills 1 to 4 s after the exit response (multi-fill exits are the level-1 size limit). MFE/MAE are bid-based per unit from the entry fill to the close of the position.

## 5. Response validity, rejections, supersession, latency, evidence
- Validity: 107/107 usable (parse, enums, schema), 0 validation errors, finish `stop` in all; the model name and `system_fingerprint` were constant across the run.
- Action rejections: **0** (107 applied: wait/AlreadyFlat 53, hold/Held 36, enter 9, exit 9). Superseded: **0**. The closest call was r0091 (latency 2,236 ms; the next bar completed **0.97 s** after the response); r0013 had 3.1 s. A slightly slower answer would have been superseded.
- Latency (simulated, ms; nearest rank, n = 107): min 1,535; p50 2,247; p90 3,905; p95 5,298; p99 15,749; max 27,223 (r0064; r0040 15,749; r0095 8,016); mean 2,908; six requests over 5 s. (The first report used a slightly different percentile convention.)
- Evidence references: 855 items, **0** unknown bar ids / fields, **0** cited values different from the supplied ones, 0 citations of null fields (re-checked independently of the validator); 0 flagged inconsistencies (no entry contradicted the stated direction). This checks cited numbers only. Evidence per response 7-8 (saturated).
- Memory truncated in 2 responses.

## 6. b90-b110 (11:38:56 to 13:13:13 IST; assessments r0065-r0085) against what happened
Context: a quiet stretch (median bar duration 251 s against 103 s for the day). Futures closed 22,571.0 at b89, traded between 22,516.4 (12:02:46) and 22,600 (13:00:05), and closed b110 at 22,586.0 (+15.0 points, +6.6 bps). The columns `fwd1` / `fwd3` are the futures close change to the next 1 / 3 bars in bps; they are hindsight and were not available to the model. Full rationale text is in `inference.jsonl`; it is quoted below only where stated, never reworded.

| Bar | End | Close | bar_ratio | dir_res % | Direction / regime / phase | Action | State | fwd1 | fwd3 |
|---|---|---|---|---|---|---|---|---|---|
| b90 | 11:38:56 | 22582.9 | +0.290 | -18.58 | neutral / range / none | wait | flat | -16.8 | -22.5 |
| b91 | 11:43:48 | 22545.0 | +0.073 | -6.81 | neutral / uncertain / none | wait | flat | +0.2 | -8.4 |
| b92 | 11:53:11 | 22545.5 | -0.083 | -7.75 | neutral / range / none | wait | flat | -6.0 | -7.3 |
| b93 | 11:54:33 | 22532.0 | -0.083 | -6.34 | bearish / uncertain / none | wait | flat | -2.7 | -3.9 |
| b94 | 11:59:00 | 22526.0 | -0.078 | -9.00 | bearish / uncertain / none | wait | flat | +1.3 | -2.7 |
| b95 | 12:02:46 | 22529.0 | -0.345 | -8.81 | bearish / trend / none | **enter_pe** | flat | -2.6 | +9.3 |
| b96 | 12:03:27 | 22523.1 | -0.555 | -5.86 | bearish / trend / none | hold | open | -1.4 | +20.8 |
| b97 | 12:03:58 | 22520.0 | -0.530 | -3.96 | bearish / trend / none | hold | open | +13.3 | +9.5 |
| b98 | 12:05:37 | 22550.0 | -0.055 | -15.24 | neutral / reversal / none | **exit** | open | +8.9 | -4.8 |
| b99 | 12:09:37 | 22570.0 | +0.713 | -11.74 | bullish / reversal / none | **enter_ce** | flat | -12.7 | -13.3 |
| b100 | 12:17:00 | 22541.3 | -0.370 | -4.89 | bearish / range / none | **exit** | open | -1.0 | -0.6 |
| b101-b107 | 12:24:58-12:51:57 | 22539-22571 | mixed | -3.9 to -8.9 | bearish/neutral, range/uncertain | wait (all) | flat | | |
| b108 | 12:56:08 | 22581.5 | +0.530 | -8.23 | bullish / trend / B | **enter_ce** | flat | +7.3 | -2.7 |
| b109 | 13:00:05 | 22598.0 | +0.365 | -13.75 | bullish / trend / C | hold | open | -5.3 | -3.3 |
| b110 | 13:13:13 | 22586.0 | -0.053 | -13.41 | bullish / trend / C | hold | open | -4.7 | +5.5 |

What the record shows (no re-interpretation of the model's reasoning): it waited through the drop to 22,520 and entered PE (trade 6) at b95 after the strongest negative bar_ratio of the window (verbatim: "bar_ratio -0.345 is the strongest bearish flow signal in the window ..."), held two bars, then at b98, a bar that opened at its low (22,520) and closed at its high (22,550), exited ("b98 is a textbook reversal bar ... One-bar reversal is not confirmed, but the risk of holding through a continued bounce outweighs ..."): -4,829.79 net, after which futures kept rising to 22,570. It then bought CE at b99 on the second bar above 22,550 with +0.7125 bar_ratio (trade 7) and exited at b100 when its own stated invalidation (close below 22,544 with bar_ratio below -0.2) was met: -7,550.71 net. After about 39 minutes of waiting (b100 to b108) it bought CE at b108 on a breakout condition it had set earlier (close above 22,575 with bar_ratio above +0.3), but only **65 of 650 units filled**; the position was held to b118 (futures to 22,635 at b116) for +684.78 net. Factual claims I spot-checked against the bars (b98 open/low/high/close; b99 CE residual -7.44 %; b104 close and bar_ratio; b106 low 22,542.6 and bar_ratio -0.758; b110 low 22,561) were all correct. Over this window the stated direction matched the sign of the next-3-bar futures change in 1 of 4 bullish and 3 of 9 bearish assessments (8 neutral), a tiny, variable-length-bar, hindsight tally that supports nothing.

## 7. Saved-response replay versus repeatability of fresh inference
- The replay is **deterministic by construction**: it feeds the stored raw responses, stored simulated latencies and the same ticks through the same engine. Identical digests prove that the engine, the event ordering, the fill model and the file writers are deterministic and that the requests the runner builds are byte-identical (0 request-hash mismatches). It says nothing about whether the model would answer the same way again.
- **Fresh inference is a different property and was not tested.** What the artifacts do show: (a) with temperature 0 and seed 20261009 the same smoke request (b26) produced the identical 5,668-character reasoning text and an identical prefix of the answer in two separate calls (the first truncated by its cap); (b) the tiny probes without temperature varied in length between the two smoke runs (baseline 52 vs 45 tokens, top_p 71 vs 75, reasoning-low 53 vs 46) while those with temperature 0 or the seed matched (66/66, 57/57, 6/6); (c) `system_fingerprint` was constant for all 107 run requests. That is encouraging but is a handful of comparisons, not a guarantee: the provider does not promise bit-identical output, and in this design one different answer changes the stored hypothesis memory and the position view, hence every later prompt, so a fresh run can diverge from the first different token. Repeatability of the model's decisions would need an explicit, separately budgeted repeat run; none was made.
