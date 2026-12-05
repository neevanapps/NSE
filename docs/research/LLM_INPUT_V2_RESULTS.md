# LLM Input Contract V2 — October 9 discovery experiment (Qwen)

**Status: one-day discovery result on an already examined Development day. Not validation, not evidence of an edge.**
V2 changed the input **and** the hypothesis-management contract together (20-bar window with pre-open bars, session/opening-range
context, enriched flow/efficiency/OI fields, expanded engine-authoritative position block, structured engine-owned hypothesis memory,
new decision instructions). No change in outcome can be attributed to any single added field. Neither a better P&L nor more coherent
explanations establish an edge.

## 1. Provenance

| Item | Value |
|---|---|
| Branch / commit | `research-llm-market-state` / `d1bee23` (V2 code) + the results commit that adds this file; baseline audit `48b7d7d` |
| Model & frozen settings | `qwen-3.8-27b`, temperature 0, seed 20261009, reasoning low, max completion 8000, strict schema — identical to V1, copied from V1 `run-config.json`, no probing |
| Timing rule | `latency-v2` (every attempt + backoff counted; only artificial pacing excluded) |
| Prompt / schema | `llm-market-state-v2`; system sha256 `3b51290303ca717f…`, schema sha256 `c64586c2b01302d9…` |
| V2 run-config sha256 | `b0452e2b59ebe8f2…` (history window 20 is recorded in it; configurable via `Contract:HistoryBars`) |
| V2 dataset | derived offline from the immutable V1 rows (hash-verified); manifest records the source manifest sha256; `artifacts/llm/2026-10-09-v2/dataset` (git-ignored, local) |
| V1 evidence | untouched: `artifacts/llm/2026-10-09/run` (original) and `…/run/corrected-latency-v2` (baseline used here) |
| Evidence committed | `docs/evidence/llm-2026-10-09-input-v2/` (config, prompt, schema, summaries, trades, per-request assessments, 3 representative requests/responses, analysis scripts) |

Commands (all via `dotnet run --project tools/LlmMarketState --no-build --`):
`derive-v2 --dataset artifacts/llm/2026-10-09-v2/dataset` → `validate` → `smoke --run …-v2/run` → `freeze` → `run` → `replay` → `report`.
Credentials came from the ignored local settings file; nothing secret was printed, hashed or committed (grep of the committed evidence for key/connection patterns: none).

## 2. Validation before paid inference

- Full solution: **1979 tests pass** (0 failures) including new `BarExtrasTests` (9) and `LlmV2Tests`; V1 tests and digests unchanged.
- Offline validation of the real V2 dataset (`validate`): 148 bars re-derived = export digest; window metadata verified on all 123 possible requests (0 failures); gap/numbering 0 failures;
  rolling efficiency / signed efficiency / return / elapsed / urgency recomputed from stored OHLC: 0 failures; session open/high/low and the 09:15–09:30 opening range vs an independent
  trade-update tape (8,371 updates, 524 before 09:30:00): 0 failures, **no extreme dated after its bar**; the one bar that straddles 09:30:00 (b26, 09:29:46.7–09:30:03.3) is resolved on ticks;
  centre-contract and band-centre flags consistent (23 contract changes, 24 band-centre changes incl. the initial assignment); futures OI: non-zero change on 126 bars, measured zero on 22, missing on 0.
- Memory, position and leakage rules are covered by unit tests (identity, revise/replace/invalidate, invalid/failed/superseded never updating memory, rejected action ≠ rejected assessment,
  engine-authoritative position after partial fills/exits, no future outcome or timestamp in any request, dictionary defines every request key).
- **Smoke** (3 technical requests, frozen V1 settings, no P&L used): all valid, none truncated, prompt ≈ 18.8–19.8k tokens, completion ≈ 3.4–3.7k, one transient HTTP 429 retried. Token estimate under-counts real prompt tokens by ≈ 9 % (estimate 17.3–18.0k vs actual 18.8–19.8k) — noted; the account margin was checked against actual figures.

## 3. Final metric inventory

**Available (62 numeric/flag fields on every ready bar, plus identity/metadata):** price O/H/L/C, change, range, close location, VWAP, duration/gap; strict flow (ratio, coverage, efficiency, fallback share) and
rolling-10 equivalents; **new:** current/rolling enriched flow and coverage, enriched fallback share, rolling efficiency and signed efficiency, trade-update counts, volume per second (current/rolling), rolling elapsed time and range;
fixed-basket residuals (CE/PE/dir/strength), re-centred band flow (cb/pb/rb, centre, re-centred flag), **separate** centre-contract supplemental metrics with token identities and change flag; futures OI (level change, current and rolling,
observation age vs time-since-change, change counts, missing vs zero), option OI deltas with freshness, OFI, top-of-book, mid-deviation; CE/PE price/OI position classes (labelled heuristics, not participant identity);
session block (open, causal running high/low with source bar IDs and instants, opening range with source times, constant bar volume); window block (requested vs actual, first start, last end, elapsed span, per-bar availability, gap count, pre-signal count);
engine-authoritative position block; model-authored memory block with age; recent-response audit block.
**Unavailable (stated to the model and in the manifest):** futures–spot basis and its change (no spot/index ticks in the dataset); adaptive-state label; option position data and participant identity of any OI change;
options enriched flow / options efficiency; `bar_vol` is constant and given once in the session block.

## 4. Operational results

| | V1 (corrected latency) | **V2** |
|---|---|---|
| Requests / valid | 107 / 107 | **109 / 105** (4 invalid, see §6) |
| Superseded responses | 0 | 0 |
| Mean request size | 22.1k chars (≈ 6.0k prompt tokens) | **64.7k chars (≈ 19.9k prompt tokens, max 20.1k)** — 3.3× |
| Tokens (prompt / cached / completion) | 645,113 / 125,952 / 205,765 | **2,172,418 / 504,832 / 260,945** (total 2.43M of the 5M run budget) |
| Simulated decision latency p50 / p90 / max | 2.2 s / 3.9 s / 27.2 s | **3.4 s / 7.1 s / 17.1 s** (run report: p90 6.2 s by its own rounding) |
| HTTP attempts / retries | 108 | 114 / 5 (all 429 “high traffic”, 7 s total inside simulated latency) |
| Quota delay at original cadence | 0 | 0 (peak ≪ effective limits; 20 % margin held) |
| API cost | not computed (no prices configured) | not computed |
| History window | none (V1 window as designed) | 20 bars every request; first request had 19 pre-signal bars; counts/spans recorded per request |

## 5. Trading results (descriptive, one day, provisional costs)

| | V1 corrected | **V2** |
|---|---|---|
| Trades (all closed, none unresolved) | 9 (3 partial entries) | **6 (all full 650-lot entries, no partials)** |
| Gross / costs / **net** | −10,318.75 / 1,694.14 / **−12,012.89** | −71.50 / 1,420.84 / **−1,492.34** |
| Max drawdown (closed) | 25,726.49 | 30,344.01 |
| Winners | 3 | 1 |
| Mean holding time | 910 s | 1,528 s |

V2 trade ledger (UTC → IST +5:30):

| # | Side/strike | Opened | Held | Qty | Net | MFE/MAE per unit | Entry → exit decision |
|---|---|---|---|---|---|---|---|
| 1 | CE 22400 | 04:00:10 | 1,188 s | 650 | **+28,851.67** | +49.25 / −4.30 | r0001 → r0022 |
| 2 | CE 22500 | 04:25:18 | 337 s | 650 | −6,372.70 | +8.05 / −11.70 | r0027 → r0031 |
| 3 | CE 22550 | 05:49:30 | 459 s | 650 | −4,875.72 | +6.45 / −7.20 | r0058 → r0062 |
| 4 | PE 22450 | 06:29:17 | 631 s | 650 | −14,079.67 | +0.15 / −23.95 | r0069 → r0074 |
| 5 | CE 22500 | 07:26:22 | 2,005 s | 650 | −3,691.55 | +9.10 / −13.20 | r0083 → r0086 |
| 6 | CE 22550 | 08:16:28 | 4,547 s | 650 | −1,324.37 | +31.75 / −7.05 | r0088 → r0109 |

**Reading this honestly:** the whole V2 improvement over V1 comes from trade 1, taken on the very first signal bar (09:30:10 IST) after the model saw the 19 flagged pre-09:30 bars in its first window.
Without that trade V2 is **−30,344** over five trades versus V1's **−25,726** over eight (excluding V1's first trade of +13,714). On the remaining trades V2 did not do better.
Trade 4 (PE entered when a three-bar efficiency condition was met near the 22520 low, exited five bars later after the reversal) lost 14,080 with MFE of 0.15/unit.
Replay and fills are deterministic, so these numbers describe model behaviour on this one day, not an expected distribution.

## 6. Hypothesis memory behaviour

- Assessments accepted 105; invalid 4; failed 0; superseded 0. Engine rejection of an action is recorded separately (decisions delivered 105, applied 105, rejected 0; every entry applied, i.e. no entry was refused by a risk/state gate).
- Invalid responses (all actions suppressed, memory unchanged, age visible next request): r0018 `summary` 505 > 500 chars; r0025 `reason` 414 > 400 chars (**bounds exceeded, never silently shortened**); r0063 and r0065 identity-rule errors
  (`prior_invalidation` wrong relative to whether a standing hypothesis existed). None of the four intended an entry or exit (intended hold/wait/wait/wait), so suppression had no trading effect on this day.
- Memory events: created 3, maintained 53, revised 40, replaced 6, invalidated 3 (nine hypotheses H001–H009, up to 29 requests each: H001 29, H009 22, H006 18).
- Status requested: maintain 53, revise 40, replace 9 (3 = initial creation), invalidate 3. Prior invalidation: not_met 91, met 11, no_prior 3.
  Revisions/replacements/invalidations with prior `not_met`: **38**, each required to carry a ≥ 20-char reason and ≥ 1 evidence item — i.e. the model did not simply mechanically hold or flip.
- Countertrend-bar effect stated: not_applicable 60, leaves_intact 19, weakens 19, invalidates 7.
- Setup labels used: continuation 39, range 31, bullish_reversal_sequence 28, conflict 5, bearish_reversal_sequence 1, none 1. **Phases A–D were never used**; phase E appeared 28 times (almost all H001 from the first request) and C once.
  The model declared the full bullish sequence at its first look at the window rather than staging through A→E.
- **Factual inconsistencies flagged by the engine (counted, not rejected): 43 in 40 responses.** 31 are one persisting level mislabel (the opening-range high 22447 was recorded as `kind: high` with source bar b26,
  whose own high is 22456) carried through H001's revisions; 8 are position/P&L wording inside the hypothesis text (forbidden by the instructions); 3 are levels (`range_high…`, `breakout_support`) that differ from b99’s high; 1 repeated-hypothesis mismatch.
  Evidence-reference errors (unknown bar/field or cited value ≠ supplied value): **0** in V2 and 0 in V1. V1’s validator did not track the second class (level provenance), so these 43 are not directly comparable to V1’s 0.

### Examples

- **Maintained / revised correctly:** H006 (b89 range) → revised at b91 to “price-flow conflict” because the range-low break had strict flow `sr=+0.07`, citing the unmet `sr<−0.3` condition → revised again at b93/b94 as efficiency rose 0.33→0.50→0.66 and the stated condition (“three consecutive bars r_eff>0.3”) was met. The entry r0069 explicitly cites that condition.
- **Invalidated by a stated condition:** H001 at b56 (two consecutive bars `sr<−0.3`, sc>0.7) → exit; H005 at b87 (two bars `sr<−0.2`); H009 at b134 (close below the 22616 consolidation low with `sr=−0.495`) → exit.
- **Failure case (coherent explanation, losing trade):** trade 4. The text is internally consistent (“Bearish trend intact: r_eff=0.692 … No invalidation condition met”) while the entry sat at the low of the move; the exhaustion signal appeared at b98/b99 and the exit followed at b99 after a 21.75/unit loss.
  A coherent narrative is not evidence of an edge.
- **Provenance weakness:** the opening-range level mislabel above shows a long-lived wrong source bar that the validation counted but did not block.

## 7. Whole-day comparison with corrected V1

- Bars assessed by both: 103. Direction agreed on 67, action on 60. Direction changes between consecutive assessments: V1 28, V2 25. V1 directions bullish 52 / bearish 31 / neutral 24; V2 bullish 65 / bearish 15 / neutral 25.
- Actions: V1 wait 53, hold 36, exit 9, enter_ce 7, enter_pe 2; V2 wait 42, hold 51, exit 6, enter_ce 5, enter_pe 1. V2 traded less, held longer, was more bullish, and used far fewer bearish assessments.
- Trade counts (V1 9, V2 6) are both inside the project's 5–10/day band.
- **Factual consistency:** no evidence-reference errors in either; V2’s new checks surfaced the level-provenance and wording problems listed above, so V2 shows *more* counted inconsistencies by construction of the stricter checks.
- **Behaviour:** V2 recognised the bullish reversal immediately (window with pre-open bars), kept hypotheses alive across quiet bars (e.g. H006 range through b100–b107) and gave dated, testable invalidation conditions; it also anchored on those conditions (entering on literal condition hits near local extremes).

## 8. Focused review b90–b110 (after the whole-day evaluation)

Quoting the model’s original assessments (full text: `docs/evidence/llm-2026-10-09-input-v2/assessments.jsonl`; reproduce with `focused_b90_b110.py`).

| Bar (IST end) | Price context | V2 original assessment |
|---|---|---|
| b90 11:38:56 | 22569→22583 rebound | r0065 **invalid** (identity rule) — action suppressed; flat, intended `wait` |
| b91 11:43:48 | 22583→22545, `sr=+0.07` | bearish/uncertain, **wait**, revise, prior not_met, countertrend “weakens”: “price-flow conflict … wait for flow to align with price” |
| b92 | 22545 flat, failed to reclaim 22570.8 | wait; maintain: “Conflict persists … No invalidation met” |
| b93 | 22532 | wait; revise: “Conflict resolving toward bearish … Revise to reflect bearish resolution in progress.” |
| b94 11:59:00 | 22526, `r_eff=0.66` | bearish/trend, **enter_pe**; revise, prior **met**: “Invalidation condition 3 met: 3 consecutive bars r_eff>0.3” (executed 06:29:17 UTC) |
| b95–b97 | new lows 22516–22520, `sr` −0.35…−0.56 | **hold**; maintain: “Bearish trend intact … PE is OTM … loss is time-decay/IV, not directional error” (b96) |
| b98 12:05:37 | +30 reversal bar, `cl=1`, `sr=−0.055` | bearish/exhaustion **hold**; maintain, “weakens”: “one bar is insufficient to exit. Watch next bar” |
| b99 12:09:37 | +20, `sr=+0.71`, `r_eff 0.66→0.01` | neutral/exhaustion **exit**; revise despite prior not_met: “No formal condition met … However r_eff=0.01 after 0.663 is a dramatic collapse … trend is clearly exhausted” |
| b100–b107 | 22541→22571 range | neutral/range **wait** ×8; hypothesis H006 maintained with the 22520–22580 range; b104 `sr=0.74` noted as “bullish flow building but no invalidation triggered” |
| b108 12:56:08 | close 22581.5 > 22580 | bullish **enter_ce**; replace (H007), prior met: “Condition 2 met: c>22580, sr 0.53>0.3, sc 0.89>0.7” |
| b109–b110 | 22598 / pullback low 22561, close 22586 | **hold**; maintain: “Pullback is a retest, not a breakdown … thesis intact” (b110, countertrend “leaves_intact”) |

Observations (descriptive, one stretch, no inference of edge): (1) the model held a losing short two bars past the first reversal bar by design (“one bar is insufficient”) and then exited on a judgement call when no written condition had triggered —
the reasoning was explicit and consistent with the instruction to justify departures; (2) at b100–b107 it correctly refused to chase the range, then entered exactly at the literal break b108, which was followed by a failed breakout at b111 (H008 replaced, exit) —
literal condition hits again coincided with local extremes; (3) b90 shows the cost of the strict bounded-schema policy (one suppressed assessment at a transition).

## 9. Replay

`replay` served the 109 saved responses with **no API call**: identical execution digest `7a6a5696…`, trade ledger digest `b1c470e0…`, gross, costs and net P&L; 0 request mismatches. Evidence: `replay-verification.json`.

## 10. Limitations and next questions

- Single, already examined day; V2 changed many things at once; the first-bar entry dominates the P&L.
- Window and token cost 3.3× V1 for no demonstrable decision-quality gain beyond the first bar.
- Level-provenance mislabel and bounds violations show validation/prompt issues to decide on before any further run; no setting was tuned here.
- No sweeps, no GPT comparison, no deployment, no broker orders, CP6.2 paused. Original V1 evidence and corrected-latency evidence are unchanged.
