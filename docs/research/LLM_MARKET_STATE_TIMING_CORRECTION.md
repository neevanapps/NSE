# Timing correction latency-v2 (applied offline to the 2026-10-09 run)

Discovery data, reduced-input replay. **No API call, no prompt or setting change.** The original run directory is byte-for-byte unchanged (checked by file hashes before and after); the corrected evidence is a separate directory `artifacts/llm/2026-10-09/run/corrected-latency-v2` (git-ignored) with `correction-record.json` (explicit version record: id `timing-correction-latency-v2`, original and corrected rules, run-config hash, both digests, changed requests, differences), `comparison.md`, `reconciliation.json`, the corrected `inference.jsonl` / `trades.jsonl` / `review.jsonl` / `run-summary.json` / `report.md`. Command: `LlmMarketState replay-corrected` (offline; needs no credentials; refuses to overwrite).

## Rule
latency-v1 (original run): HTTP 429 attempts and the backoff after them were excluded from the simulated latency as "quota wait". latency-v2 (correction): the duration of every attempt and every retry backoff is counted, for provider-capacity, transport, server and account-rate-limit failures alike; only the artificial wall pacing used to accelerate the historical run is excluded. The simulated quota delay at the original cadence is unchanged and separate. (When a real rate-limit wait and a simulated quota delay both occur they add; this is conservative and none occurred in this run.)

## Result for this run
Exactly one response time changed: r0024, +1,197 ms (04:21:09.8431900 -> 04:21:11.0401900 UTC). 107 requests, **0 request mismatches** (every corrected request is byte-identical to the saved one, so every saved response was reused as is), 0 API calls. A control replay under the original rule (in memory, nothing written) reproduces the original execution digest, so the code change leaves that path identical. Net P&L, gross, costs, quantities, prices, MFE, MAE and exit reasons are unchanged: **0 economic differences, 8 timing / derived / digest differences**:

# Timing correction timing-correction-latency-v2: original versus corrected (offline replay of saved responses)

Created 2026-10-10T08:22:30.2456613+00:00 at commit `8c5fb875bf9d26b8bd6c2aebe6423b30e483a713`. Reason: latency-v1 excluded HTTP 429 attempts and the backoff after them as quota wait; r0024's 429 was the provider's capacity queue (queue_exceeded) with the account quota nearly untouched, so a live system would have waited for it.

Rule: latency-v2: simulated decision latency = simulated quota delay at the original cadence + the duration of EVERY API attempt (failed or not) + EVERY retry backoff, for provider-capacity, transport, server and account-rate-limit failures alike. Only the artificial wall pacing inserted to accelerate the historical run within wall-clock quotas is excluded. (latency-v1 had excluded HTTP 429 attempts and the backoff after them.)

- Original run (unchanged): `D:\Projects\NSE-phase1\artifacts\llm\2026-10-09\run` (timing rule latency-v1, run-config sha256 `41de07451e07a2dcab6f2775288e34ef1dbc9c77462b788754a41af1fa1492ff`). Corrected evidence: `D:\Projects\NSE-phase1\artifacts\llm\2026-10-09\run\corrected-latency-v2` (rule latency-v2). API calls made: 0. Request mismatches (the corrected replay built a different request than the saved one): 0.
- Requests 107; response times changed: 1.
- Net P&L original -12,012.89 / corrected -12,012.89. Execution digest original `62f2f13457535c8b3e73855b1000b25c06792193dd593406b172e0e624cda150` / corrected `97647786e85806b991a351c3559f9f6ab9998bdcda754d77874b3ba52e84fa77`; trade-ledger digest `09810c89f82ff3cbb7fd7beed0016912d3ab39a2bfe0a91be422e1cb5579d920` / `4fa2f2ab3698ac7d4d9653a07ea9b786b98aea37b696c183395476f82ab73c59`.

## Reconciliation of r0024 (full precision)

Request instant 2026-10-09T04:21:07.2161900+00:00.

| Attempt | Started (wall, UTC) | Backoff before (ms) | Duration (ms) | HTTP | Error |
|---|---|---|---|---|---|
| 1 | 2026-10-10T07:34:43.6325707+00:00 | 0 | 337.5094 | 429 | HTTP 429: {"message":"We're experiencing high traffic right now! Please try again soon.","type":"too_many_requests_error","param":"queue","code":"queue_exceeded"} |
| 2 | 2026-10-10T07:34:44.8425522+00:00 | 859.4285 | 2626.6537 | 200 |  |

Sum of durations 2964.1630999999998 ms + sum of backoffs 859.4285 ms = 3823.5915999999997 ms (corrected latency; original rule used 2626.6537 ms). Artificial wall pacing 0 ms is excluded. Response: original 2026-10-09T04:21:09.8431900+00:00 -> corrected 2026-10-09T04:21:11.0401900+00:00.

## Differences found by the normal engine (nothing patched by hand)

| Area | Item | Original | Corrected | Kind |
|---|---|---|---|---|
| decision application time | r0024 | 2026-10-09T04:21:09.8431900Z True EntryEpisodeStarted | 2026-10-09T04:21:11.0401900Z True EntryEpisodeStarted | timing |
| entry order (intent) time | r0024 | 2026-10-09T04:21:09.8431900Z qty 650 limit 125.0000 ask 125.0000 | 2026-10-09T04:21:11.0401900Z qty 650 limit 124.6500 ask 124.6500 | timing |
| entry fill | r0024 | 2026-10-09T04:21:10.8431900Z qty 650 @ 124.6500 src 141268786 | 2026-10-09T04:21:12.0401900Z qty 650 @ 124.6500 src 141269139 | fill |
| position opened | pos_133dba4ef146860e3f618ad80d82f5cf | 2026-10-09T04:21:10.8431900Z qty 650 avg 124.6500 | 2026-10-09T04:21:12.0401900Z qty 650 avg 124.6500 | timing |
| trade ledger | trade 2 opened | 2026-10-09T04:21:10.8431900+00:00 | 2026-10-09T04:21:12.0401900+00:00 | timing |
| trade ledger | trade 2 holding seconds | 132.234215 | 131.037215 | derived from timing |
| digests | execution digest | 62f2f13457535c8b3e73855b1000b25c06792193dd593406b172e0e624cda150 | 97647786e85806b991a351c3559f9f6ab9998bdcda754d77874b3ba52e84fa77 | expected when any timestamp moves |
| digests | trade ledger digest | 09810c89f82ff3cbb7fd7beed0016912d3ab39a2bfe0a91be422e1cb5579d920 | 4fa2f2ab3698ac7d4d9653a07ea9b786b98aea37b696c183395476f82ab73c59 | expected when any timestamp moves |


## Differences that are expected even though P&L is unchanged
- The decision application time, the entry order time and the entry fill time of r0024 move later by the latency difference (the engine applies the answer at its new response instant and the 1 s execution latency follows).
- The entry order records a different qualifying ask (125.00 at the earlier instant, 124.65 at the later one) and the fill a different quote source row (141268786 vs 141269139): the quote book changed between the two instants, but both show the same ask of 124.65 with 1,365 displayed units, so the fill price and the 650-unit quantity are identical (the original marketable limit of 125.00 filled at the then-current ask of 124.65).
- Holding time falls by 1.197 s (entry later, exit unchanged); the position-opened timestamp moves.
- The execution digest and the trade-ledger digest differ because they hash timestamps and quote source ids, not only economics. This is expected whenever any timestamp moves and does not indicate a change in outcome.
- MFE and MAE are unchanged here because the bid extremes did not fall inside the 1.2 s that left the window; in general they are path-derived and could change when the entry moves.
- Supersession is unchanged (the next bar, b50, completes 2 min later); in a different session a later answer could newly be superseded, which is an expected corrected outcome (covered by a test), not a regression.

## Regression tests
Full suite 1960/1960: latency-v2 sums every attempt and backoff and excludes only pacing; the runner applies the configured rule to the response instant; the original rule remains reproducible (control replay); a corrected offline replay of an entry decision moves orders and fills through the normal engine and leaves the original files untouched; a decision with no market effect changes only its application time; a later answer can be superseded; mismatching requests are reported, never hidden.
