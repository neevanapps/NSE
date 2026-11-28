# Directional Res % in the three option summary grids: design and impact (for approval)

Status 2026-11-28: **not implemented.** It needs producer and schema changes. The old residual grid has been removed from the Dashboard; its producer, persistence and calculations are untouched.

## What exists

* Anchor frozen at 09:30: for the 09:30 centre ±2 strikes only (up to 5 CE + 5 PE), each contract's mid, IV, and the synthetic underlying and future.
* Per bar: a basket-level residual for that fixed set (and for the centre alone), from mids sampled at the diagnostic instant, at most 5 s old.

## Why the grids cannot use it

Each summary grid holds its own five CE and five PE around the latest close ATM (−1, 0, +1 step), so together ATM−3..ATM+3, and the ATM moves during the day. Those contracts mostly have no 09:30 anchor and no per-contract residual. Copying the fixed-basket value into three grids is excluded by the requirement.

The stored per-strike rows cannot reproduce the methodology either: they hold the mid at the bar end (not at the diagnostic instant) and nothing frozen at 09:30.

## Proposed design

1. **Anchor, all contracts of the frozen session universe** at 09:30: mid, IV (same solver, same synthetic underlying and 5 s freshness), quote time. New additive table; the existing anchor table and its two variants are unchanged. A contract without a fresh quote at 09:30 has no anchor for the day and is shown as excluded.
2. **Per contract and completed bar**: actual mid and expected price (existing formula: anchor synthetic + future move since 09:30, current time to expiry, 09:30 IV), same diagnostic instant and freshness. New additive sidecar (not new columns on the strike rows, so their version and attestation stay valid), with the same verify-on-restart rule as the other sidecars.
3. **Grid value per bar** (existing side formula applied to the grid's contracts): side % = 100 × Σ(actual − expected) / Σ(09:30 mid); directional = CE % − PE %.
4. **Window value**: contracts of the grid at the displayed bar, held fixed across the window; arithmetic mean of the per-bar directional values over the completed bars of the window.

## Decisions needed

| # | Question | Recommendation |
|---|---|---|
| 1 | A contract lacks a value in one bar of a window | Exclude it from the whole window (consistent identities); cell shows `n/5` per side |
| 2 | Fewer than five qualify on a side | Show the value with `partial`, unavailable when a side has none |
| 3 | Day window, and windows reaching before 09:30 | Average bars from 09:30 on only, labelled; fixed windows reaching before 09:30 unavailable |
| 4 | A 09:30 anchor missed (late start, stale quote) | Never anchor later; unavailable for the day |

## Impact

| Area | Impact |
|---|---|
| Schema | one migration, two new tables; no change to existing rows |
| Producer | anchor once per session (about 60 IV solves for the universe seen on 2026-11-23); per bar about 60 pricings: negligible against the bar interval |
| Storage | about 60 rows per bar (about 10,000 for a day like 2026-11-23, comparable with the strike rows) |
| Dashboard | one more indexed read for the same seven strikes the summary already loads |
| Recovery | new sidecar must be rebuilt and verified on restart: new tests |
| Certification | Observer recovery, performance and Dashboard certification must be repeated. Not realistic before Monday 30 November |
