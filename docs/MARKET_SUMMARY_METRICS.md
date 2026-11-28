# Market Summary – metric aggregation contract

Branch `feature/market-summary-paper-engine-v2`. Implementation: `NiftySignal.MarketSummary` (pure, no I/O). Tests: `NiftySignal.Tests/MarketSummary`. Not deployed.

## 1. Scope and invariants

* Five rows per grid: **5 Bars, 10 Bars, 50 Bars, 100 Bars, Day**. Completed bars only. For a target completed bar `N` a window of `k` bars is bars `N-k+1 .. N`; **Day = bars 1 .. N** (session start through the pinned boundary). Nothing after `N` is read.
* Fewer than `k` completed bars ⇒ the row is **INSUFFICIENT DATA** (`— – INSUFFICIENT DATA`), never zero and never a shorter window.
* **One fixed basket** for all five windows: one centre `K`, one expiry, strikes `K-2Δ..K+2Δ` (Δ = gap to the next listed strike above `K`, the one below if none), exact CE and PE tokens. History is never re-classified by each bar's own centre.
  * Auto Follow ON: when a new completed bar changes the centre the basket is re-resolved once and every window is recomputed. Manual pin: the basket stays fixed. A historical (pinned) capture uses the centre of the target bar `N`, never a later one.
* Classification: CE – ITM at `K-2Δ, K-Δ`; ATM at `K`; OTM at `K+Δ, K+2Δ`. PE – OTM at `K-2Δ, K-Δ`; ATM at `K`; ITM at `K+Δ, K+2Δ`.
  * ATM grid = centre CE+PE (**2**); ITM = lower two CE + upper two PE (**4**); OTM = upper two CE + lower two PE (**4**); TOTAL = all **10**.
* **Contract inclusion (per metric family, see section 5):** FLOW metrics (volume, strict, enriched, OFI, MicroDev, activity) include a contract only when a stored row exists for **every** bar of the window; LEVEL metrics (price, OI, i.e. end minus start) need only the window's **first and last** bar. IV, Delta and Vega changes are per-contract percentages between two exact bar boundaries (section 2.1). No bridging, no zero-fill, no substitution of another strike / expiry / token. Coverage shows both: `10/10 – FULL`, `9/10 – PARTIAL (levels 10/10)`, `— – INSUFFICIENT DATA`. Unresolved basket slots (strike not listed / side missing) appear in the coverage's missing list.
* A metric a stored row version does not carry (OFI / MicroDev on v1; Delta / Vega on v1/v2) is **unavailable (null / "—"), never zero**. The per-bar version choice (v3 > v2 > v1, one row per bar+contract) is made by the mapper.
* Direction = **CE − PE** for Price, Roll, Strict, Enriched, MicroDev, OFI, IV, Delta, Vega (percentage points, section 2.1), Activity; **PE − CE for OI**. Direction ratios use the **combined numerators / denominators**, never a subtraction of displayed percentages.

## 2. Catalogue (per contract over a window → side aggregate over included contracts)

| Metric | Source field(s) (`adaptive_option_strike_bars`) | Raw unit | Window aggregation (per contract) | Cross-contract (CE side / PE side) | Ratio (`Num/Den×100`) | Direction | Missing data |
|---|---|---|---|---|---|---|---|
| Volume | `TotalQuantity` | contracts qty | Σ | Σ | – | – | – |
| Strict | `StrictDelta`, `TotalQuantity` | qty | Σ delta | Σ | `ΣStrictDelta / ΣTotalQuantity` (pooled) | CE−PE; ratio = (ΣCE−ΣPE)/(ΣDenCE+ΣDenPE) | den 0 ⇒ ratio n/a |
| Enriched | `EnrichedDelta`, `EnrichedBuy+Sell+Unknown` | qty | Σ | Σ | `ΣDelta / Σ(B+S+U)` | as Strict | den 0 ⇒ n/a |
| OFI | `NetOfi`, `GrossOfi` (v2+) | qty | Σ over bars with both present | Σ | `ΣNet / ΣGross` (Gross = Σ\|valid contributions\|, never \|net\|) | as Strict | no valid bar ⇒ n/a; invalid-book boundaries already break/rebaseline upstream |
| MicroDev | `MicroDevTimeWeighted`, `TobTimeWeighted`, `TobUsableSeconds` (v2+) | price units | usable-seconds weighted | usable-seconds weighted over all contract-bars | `Σ(TOB·w)/Σw` (= TOB·100; MicroDev = Spread/2·TOB) | raw CE−PE; ratio (TOBce−TOBpe)/2·100 | `w ≤ 0` bars skipped |
| Price | `PriceStart` (first bar), `PriceEnd` (last bar) (mid) | price | `end − start` | arithmetic mean of valid contracts | `ΣChange / ΣStart` (start > 0) | CE−PE; ratio (ΣCE−ΣPE)/(ΣStartCE+ΣStartPE) | start ≤ 0 or null ⇒ contract invalid for Price |
| Roll ΔPx | `PriceEnd(b) − PriceStart(b−9)` per bar b (exact-strike ten-bar roll) | price | mean of valid per-bar observations in the window (valid only if all ten bars b−9..b exist, start > 0; history before the window is read; **no bridging**) | mean of contracts' means | `ΣRoll / ΣRollStart` over all observations | as Price | no valid observation ⇒ n/a |
| IV | `IvStart`, `IvEnd` (vol points) | IV pts | level = end IV; change = **% change**, section 2.1 | level: mean of valid contracts; change: equally weighted mean of per-contract % | the value is already a percentage | CE−PE, percentage points | section 2.1 |
| OI | `OiStart`, `OiEnd` | qty | `OiEnd(last) − OiStart(first)` | Σ of valid changes | `ΣChange / ΣStartOI` | **PE − CE**; combined valid start OI | start ≤ 0 / null ⇒ contract invalid |
| Delta | `DeltaStart/End` (v3, raw) | raw delta | level = end; change = **% change of the magnitude**, section 2.1 | as IV | as IV | as IV | section 2.1 |
| Vega | `VegaStart/End` (v3, per 1.00 vol) | raw vega | level = end; change = **% change**, section 2.1 | as IV | as IV | as IV | section 2.1 |
| Activity | `TotalQuantity` ÷ bar duration | qty / s | `Σqty / Σ valid elapsed seconds` (bars with duration > 0); **never a sum of per-bar rates over time** | Σ of contracts' rates | – | (CE−PE) / (CE+PE) | no valid elapsed time ⇒ n/a |

**TOTAL** (all ten): additive and flow metrics are summed, ratios are pooled (ratio of sums), MicroDev is time-weighted, price is **averaged across valid contracts (never summed)**, activity is summed. IV / Delta / Vega changes follow section 2.1.

### 2.1 IV, Delta and Vega % change (owner decision, 2026-11-28; `GreekChangeCalculator`)

Per contract, then one equally weighted arithmetic mean per side:

| Greek | Per-contract change (%) |
|---|---|
| IV | `100 × (current − previous) / previous` |
| Delta | `100 × (\|current\| − \|previous\|) / \|previous\|` |
| Vega | `100 × (current − previous) / previous` |

* `CE` = mean of the valid CE contracts, `PE` = mean of the valid PE contracts, **`Dir` = CE − PE in percentage points (pp)**. Not a ratio of summed values: a contract with a large starting value has the same weight as any other. Nothing is inverted and nothing is multiplied by 100 a second time (`Metric.Ratio` repeats the value, which is what the frame metrics `opt.*.{iv,delta,vega}.*:pct` carry).
* **Boundaries**: `current` = the contract's stored value at the end of bar `B`; `previous` = the same token's value at the end of bar `B−N`. Day, and a window that reaches bar 1, use the stored session start value of bar 1. No other bar, strike, expiry or token ever stands in, and interior bars are not required.
* **Exclusion** (the contract drops out of that Greek only, with a reason): unresolved basket slot; no verified row at either boundary; missing value (no fresh quote, solution or Greek); non-finite value or result; `previous` zero or negative; negative IV / Vega at the end. A near-zero positive `previous` is **not** clamped or thresholded (a policy, if the data shows instability, needs approval).
* **Coverage**: FULL only with every contract of both sides (Total 5 CE + 5 PE; ATM 1 + 1; ITM / OTM 2 + 2). Otherwise the cell shows `partial CE a/b PE c/d`; if either side has no valid contract the direction is unavailable (`—` with the counts), never zero. The tooltip gives both boundaries, both side averages and every excluded contract with its reason.
* Computed per window, independently of the flow-metric contract inclusion of section 1, so the cells can be available when the other columns are not.
* Raw stored IV / Delta / Vega values, their storage and the detailed grids' level values are unchanged. The Dashboard `Delta ×100` / `Vega ×100` display scaling does not apply to these percentage cells.
* `OPTION CONTEXT` (bar rows, AVG, DAY AVG) is a different computation (change of the aggregated values in `AdaptiveRatioGrid`) and is **not** covered by this change.
* No Paper Engine V2 strategy shipped in the repository reads an `iv` / `delta` / `vega` metric; frame values of those metrics recorded before this change have the old meaning and are not comparable.

## 3. Futures summary (single contract, `adaptive_future_bars` + `adaptive_futures_supplemental_bars`)

Same windows / completeness rules; a missing stored bar ⇒ PARTIAL (values from the bars present). Price = `Close(last) − Open(first)` (ratio over first open); Volume Σ; Strict `ΣStrictDelta/ΣVolume`; Enriched `ΣDelta/Σ(B+S+U)`; OI = `OiClose(last) − OiOpen(first)` over first OI; MicroDev usable-seconds weighted; OFI `ΣNet/ΣGross` (v3 sidecar only); Activity = `ΣVolume / Σduration`. India VIX (Phase 3) is added to this grid separately.

## 4. Known limits

* A contract with a hole anywhere in the window drops out of that window entirely (conservative); coverage says so.
* Direction for multi-contract groups assumes the same contract count on both sides; with unequal counts (partial coverage) the numerator/denominator ratio is still exact (ratio of sums) while the raw direction compares means – coverage marks that case PARTIAL.
* Day on a session that started late (`ObservationStartUtc` after 09:15) covers the stored bars from bar 1.

## 5. What a missing contract bar means (audited from source, 2026-10-31)

Evidence: `AdaptiveStrikeProjection.Build`, `AdaptiveObserverEngine` (strike projection), `AdaptiveSupplementalPersistence.PersistOrVerifyStrikesAsync`, `AdaptiveStateRecoveryService`, `AdaptiveObserverWorker`.

| Possible meaning | Established by source? |
|---|---|
| (b) "no trade / no activity, row omitted" | **No.** `Build` iterates the WHOLE frozen universe every completed bar and emits a row for every contract, including zero-activity ones (`TotalQuantity = 0`, deltas 0, price/IV/OI null when there is no evidence). A silent contract has a row; a row's absence is not "no trades". |
| (c) "contract not eligible this interval" | **No.** The universe (`OptionUniverseJson`: every option of the nearest expiry) is frozen once per session; eligibility never varies per bar. A contract outside the universe makes the basket slot unresolved (reported, never substituted). |
| (a) "expected bar not captured / persisted" | **Yes - this is the only way a row is absent.** Rows of one bar are inserted with one `AddRange` + one `SaveChanges` (atomic per bar), so a partial set within a bar is not produced by the code; a whole bar is absent when its sidecar write failed (failures are swallowed after logging because the strike table is a display sidecar; the worker retries unverified bars while it runs), when the bar predates the strike sidecar (v1 introduced 2026-10-13) or the session ran without strike projection (historical seed), or after manual damage. A restart replays the bars and inserts any missing rows (mid-session backfill), so gaps self-heal on the next recovery. A stored-vs-recomputed mismatch leaves the stored rows untouched. |
| (d) other | Version mix: one bar can carry v2 and v3 rows after a replay backfill; the reader takes v3 > v2 > v1 per bar. Column nulls inside a row (no fresh quote, no book, no IV) mean "no evidence in that bar", which is different from a missing row. |

Consequences, implemented and tested:

1. **A missing row is a data-integrity gap, never a zero.** Within existing rows, `TotalQuantity = 0` etc. are real zeros (cumulative-counter differences with a complete universe), and are summed as zeros.
2. **Flow metrics are additive over bars, so a hole makes the window sum unknowable:** the contract is excluded from the flow metrics of that window (not partially summed, not zero-filled); coverage `Included` falls.
3. **Level metrics telescope:** the end of bar `k` equals the start of bar `k+1` (same cumulative snapshot), so `end(last) − start(first)` is exact across an interior hole. They are computed from the first and last bar and need no interior row. A hole at the first or last bar removes the contract from the window entirely. Roll ΔPx requires all ten bars of each observation (no bridging).
4. Coverage reports expected vs observed for both families (`LevelIncluded`), so a hole is visible instead of silently averaged away. When a window has no contract with the required rows the row is `— – INSUFFICIENT DATA` / the metric is unavailable.
5. This section refines an earlier draft ("a contract with any hole drops out of the whole window"): that was correct for flow metrics but needlessly discarded level information. The aggregation formulas themselves (sections 2-3) are unchanged.

## 6. India VIX in the Futures Summary

* **Source:** the raw `ticks` table, instrument-master row of type `Vix` (token `26017`, `InstrumentUniverseResolver.IndiaVixToken`; the Dashboard resolves it from the master for the session date and refuses a missing or non-unique row). Already ingested and subscribed; nothing is added to the subscription path, nothing is persisted, and no futures order-flow calculation is involved. The observer does not read it.
* **Alignment (causal):** an observation's availability is `max(ExchangeTimestamp, ReceivedAt)`. The point at an instant is the latest valid (finite, > 0) observation with availability `<=` that instant - never a later one. The read is one scoped range query that excludes anything exchanged or received after the boundary.
* **Instants:** end = `EndAvailableAtUtc` of the target completed bar; start = `StartAvailableAtUtc` of the first bar of the window (Day: bar 1 = the session start). Level = value at the end; Change = end - start; Change % = change / start x 100 (start > 0).
* **Freshness limit: 60 s, PROVISIONAL.** Derived from the real cadence (local copy, 23 sessions 2026-09-04..2026-10-09, 09:15-15:30 IST, distinct exchange timestamps): median gap 2-3 s, p95 7-22 s, p99 13-46 s, largest gap 35-336 s. 60 s exceeds every sampled session's p99; it is deliberately not the 5 s spot rule. The limit is inclusive. To be re-derived as sessions accumulate.
* **Missing data:** an observation older than the limit gives a Stale point (value withheld, age shown), none at all gives Missing; Change and % need BOTH points usable. Nothing is backfilled, interpolated, carried across a gap, or guessed; no fabricated history. A failed or unconfigured VIX read leaves the rest of the summary untouched and says why in the cell title.
* **Pinned screenshots:** the same rule at the target bar's boundaries, so no future observation can appear.

### 6.1 Freshness evidence (validation, local copy, 22 sessions 2026-09-04..2026-10-09)

Instrument mapping confirmed: `instruments` rows for token `26017` = "India VIX", `InstrumentType.Vix`, underlying NIFTY, present on all 32 as-of dates of the local copy (exactly one per date). Share of market time (09:00-15:30 IST) that would be reported **stale** for a given limit, i.e. time spent more than the limit past the last distinct exchange timestamp:

| limit | worst session | median session | sessions since 2026-09-29 |
|---|---|---|---|
| 30 s | 9.7 % (09-04) | ~1.7 % | 0.03-0.8 % |
| **60 s (policy)** | 3.5 % (09-04), 2.7 % (09-21) | ~0.2 % | 0.00-0.03 % |
| 120 s | 1.1 % (09-21) | 0 % | 0.00 % |

The feed was visibly sparser in September (p99 gap 25-46 s) than in the October sessions (p99 13-20 s), so 60 s is justified by the recent cadence and exceeds every session's p99 gap, but an early-September-style feed would show the VIX unavailable for a few percent of the day. **Recommendation (not applied):** keep 60 s; if a dense-feed assumption is judged too tight, 120 s would cut the worst-session stale share to about 1 % at the cost of calling a two-minute-old VIX current. The policy is a constant (`VixSummaryCalculator.FreshnessLimit`) and was not changed. Note a gap can also mean the value genuinely did not change (no tick is a possible quiet market), which a feed with no heartbeat cannot distinguish; stale therefore means "not confirmed within the limit", shown as such.

## 7. Dashboard presentation changes (2026-11-02, branch `feature/dashboard-simplify-microdev-livequote`)

Presentation only. No metric, producer, aggregate, registry unit, strategy threshold, Host or database behaviour changed.

* **Sections shown** (in this order): FUTURES SUMMARY, TOTAL SUMMARY, Futures - exact adaptive bars, OPTIONS - FIXED STRIKE HISTORY (CORE DIRECTION + OPTION CONTEXT), CE / PE theoretical residual. The ATM / ITM / OTM summaries are no longer rendered (Dashboard or Telegram screenshot); their aggregation (`OptionSummaryCalculator`, `MarketSummaryView.Grids`), data loading and the V2 registry entries are untouched.
* **TOTAL SUMMARY** is one table (`data-grid="summary-total"`): Window, Coverage, Price Dir, Roll Dir, Strict Dir, Enriched Dir, OI Dir (PE - CE), MicroDev Dir, OFI Dir, IV Chg% Dir, Delta Chg% Dir, Vega Chg% Dir (section 2.1; before 2026-11-28: IV Dir, Delta Dir x100, Vega Dir x100), Activity Dir, Depth L5 Dir, OFI5 Dir, MicroDev5 Dir; the same ten-contract ATM+-2 basket, windows and coverage rules as section 1.
* **Standalone MicroDev cells are displayed inverted: displayed = -raw MicroDev** (Futures Summary, detailed Futures grid incl. AVG / DAY AVG, Options CORE DIRECTION CE / PE columns incl. AVG / DAY AVG). **Every MicroDev DIRECTION is the RAW CE - PE and is NOT inverted (owner correction 2026-11-25: TOTAL `MicroDev Dir`, CORE DIRECTION `MicroDev Dir` and `MicroDev5 Dir`, incl. AVG / DAY AVG)**; it is derived from the raw CE / PE values, not from the displayed inverted cells. Implemented once, at render time, in `MicroDevDisplay` (raw and numerator are negated together, so the ratio flips sign; the denominator is untouched; zero stays zero). It is labelled `(Inv)` and a legend is shown. It is a UI interpretation, not an approved strategy signal, and no trading rule consumes it (a test asserts `MicroDevDisplay` is referenced nowhere outside the Dashboard).
* **Current direction-display contract (2026-11-28):** IV, Delta and Vega % change directions are displayed as calculated (CE − PE, pp), **not inverted** (this supersedes the 2026-11-24 inversion of IV Dir and Vega Dir). MicroDev Dir is RAW since 2026-11-25 (label `MicroDev Dir`). OI Dir stays PE - CE; OFI Dir and the Strict / Enriched deltas are raw. Notes dated earlier that describe an inverted IV / Delta / Vega are historical.
* **Colour**: sign only (existing subtle green / red; zero, missing and non-finite stay neutral), no thresholds. Futures: price, strict, enriched, MicroDev (inverted), OFI and the other directional rolling cells. Options CORE DIRECTION / OPTION CONTEXT: CE, PE and Direction cells of the signed metrics (Activity is never tinted). TOTAL: all eleven Direction columns. Residual: the signed residual percentages and their deltas. A tint is the sign of the defined metric, not a bullish / bearish call (a positive PE value is not automatically bullish for NIFTY).
* **OPTION CONTEXT** fills 100 % of its container; it scrolls horizontally inside its wrapper only when the columns need more room.
* **Sticky NIFTY LIVE QUOTE** shows the current incomplete adaptive bar, labelled Provisional, from `adaptive_observer_runtime` (the only authoritative source): bar number (last completed + 1), start time, elapsed, quantity / 13,650 / %, runtime heartbeat and last processed source tick (source times), and the Dashboard refresh time (separate). Open / High / Low / last price / trade-update count are NOT persisted by the Host for the incomplete bar and are shown as unavailable (a Host change would be needed; not made). A runtime heartbeat older than 10 s is shown as Stale (last known state), a closed session as Closed, an observer that is not Live as such; an inconsistent quantity is Unavailable, never clamped. Historical (pinned) captures show only the completed-bar identity, never live provisional values.


## Top-5 event-based depth columns (2026-11-25, `futures-depth5-v2` / `options-depth5-v2`)

* Per completed futures bar the engine accumulates over the bar's DISTINCT, COHERENT, valid five-level snapshots (each counted once; identical repeats, Level-1-only changes, crossed / non-monotone / incomplete books and no-depth rows never count; nothing is zero-filled; **no elapsed time is a weight**): `SumBidNotional`, `SumAskNotional`, `ValidDepthEvents`, `SumMicroDev5` (= SUM HalfSpread x TOB5), `SumTob5`, `ValidMicroDev5Events`, plus OFI5 `Net` / `Gross`. A bar with no eligible event has NULL sums (unavailable).
* **Futures Summary** adds `OFI5` (= SUM Net / SUM Gross) and `MicroDev5 (Inv)` (= SUM SumMicroDev5 / SUM events; ratio = mean TOB5 x 100; shown inverted like the Level-1 MicroDev); `Depth Imb L5` = (SUM Bid - SUM Ask) / (SUM Bid + SUM Ask). Windows 5 / 10 / 50 / 100 bars and Day, all ending at the same completed bar; every value is a ratio of window SUMS, never an average of per-bar percentages.
* **Total grids** (ITM-shifted, ATM, OTM-shifted) add `OFI5 Dir` and `MicroDev5 Dir` (RAW CE - PE) and keep `Depth L5 Dir`. CE and PE are pooled separately: Depth Dir = CE ratio - PE ratio (each side normalized by its own pooled notional); MicroDev5 Dir raw = CE raw - PE raw, ratio = (CE mean TOB5 - PE mean TOB5) / 2 x 100; OFI5 Dir = (SUM CE net - SUM PE net) / (SUM CE gross + SUM PE gross).
* Coverage (unchanged all-bars discipline, nothing relaxed): Depth and MicroDev5 count a contract only when EVERY bar of the window has an attested row with >= 1 eligible event; OFI5 counts a contract with an attested row in every bar (bars without a valid transition add nothing, like the Level-1 OFI). The cell shows `included/expected` and the eligible-event total; the tooltip of an unavailable Depth cell separates "no attested row" from "no coherent depth event in a bar".
* Why `Depth L5 Dir` is often unavailable: the all-bars rule means ONE contract bar with no coherent depth event (an illiquid strike with no depth update inside a volume bar, only Level-1 changes, an invalid book) or one bar without an attested row removes that contract from the whole window, and BOTH sides need at least one contract. Not relaxed; a partial policy (e.g. a minimum bar share) would be a separate approval item.
* **Zero-duration (split) bars**: a bar whose start equals its end receives no events by construction (boundary `(start, end]`), so under the all-bars rule every window containing one has no Depth L5 / MicroDev5 value for ANY option contract. How often this occurs is not yet measured.
* **Unavailability diagnostics (2026-11-28; no value or coverage rule changed)**: every unavailable depth cell's tooltip states why - insufficient completed bars; unresolved contract; no sidecar row stored; row withheld (marked unverified / no attestation / changed since attested / tables unreadable); only invalid or incoherent books; feed gap; no five-level depth in the feed; only repeats of the held book; no depth message; books received but none eligible; no valid OFI5 transition; or a row that counts events without usable sums (defect) - per contract with bar numbers. An available but partial value names what did not contribute. A genuine zero is a shown value with no reason. The Top-5 switch itself is Observer configuration and not visible to the Dashboard: when it is off the cells report "no sidecar row stored" and the grid note says no attested rows exist.
* **Log**: `DepthDiagnosticsLog` writes a Dashboard warning when a cell of the four summary grids becomes unavailable or its excluded contracts / causes change (not when only bar numbers move), and an information entry when it returns; fields: session, bar, grid, window, family, bar range and UTC bounds for the raw ticks, contributing CE/PE counts, basket tokens, reason. Insufficient history and historical (older-bar) views are not logged. It is evaluated when the Dashboard loads the summary, so nothing is logged while no page is open.
* v1 (`*-depth5-v1`, time-weighted) rows are never rewritten, relabelled or served as v2: readers select the current version string only, the options attestation and verification markers are keyed by version, and the additive migration `AddDepth5EventBasedColumns` only adds nullable columns (v2 rows leave the legacy `*TimeWeighted` columns NULL).

### Dashboard MicroDev Dir vs the strategy metric `opt.total.microdev_inv.dir` (intentional difference, 2026-11-25)
* Dashboard (display only): `MicroDev Dir` / `MicroDev5 Dir` = RAW CE - PE (no sign flip); the standalone Futures / CE / PE MicroDev cells keep their inverted display.
* PaperEngineV2 (strategy-consumed, UNCHANGED): `opt.total.microdev_inv.dir:raw` is still built in `MarketStateFrameBuilder` as `-(raw CE - PE)` from the same `OptionSummaryCalculator` Direction value. Its name, sign, registry entry and every strategy that reads it are untouched because strategy inputs must not change with a display correction.
* Consequence: for the same bar the strategy metric is the NEGATIVE of the Dashboard `MicroDev Dir`. This is deliberate and documented; reconciling or renaming the strategy metric is a separate decision that would change strategy behaviour and needs its own approval.
