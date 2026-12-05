# Live Composite Market State Dashboard V1 — implementation report (2026-12-05)

SHADOW ONLY. No commit, push, merge or deploy has been done. Awaiting owner review.

## 1. Repository status
Worktree `C:\Users\user\NiftySignal-work\consolidation-20261205\market-state-wt`, branch `feature/market-state-live-v1`, base `5f33b21`. All changes uncommitted.
- Modified: Dashboard `Home.razor`, `NiftySignal.Dashboard.csproj`, `Program.cs`, `Services/AdaptiveObserverDataService.cs` (additive read methods only), `wwwroot/app.css`; `NiftySignal.Tests.csproj`; `NiftySignal.slnx`.
- New: `NiftySignal.MarketState/` (library, references MarketSummary only), `Dashboard/Services/MarketState/`, `Dashboard/Components/Pages/MarketState.razor` (`/market-state`), `NiftySignal.Tests/MarketState/`.
- No PostgreSQL schema or migration. No Host, Observer, Execution or Phase A change. No production formula change.

## 2. Methodology implemented
Nine metrics: Futures (Price Dir, Enriched Dir, OFI5, raw MicroDev5) and Total Options ATM basket (Greek Delta Dir, Enriched Dir, Activity Dir [provisional], OFI5 Dir, raw MicroDev5 Dir). Fixed 13,650-volume bars; windows 5/10/20; production MarketSummary calculators; `S=100*tanh(1.09861228866811*x/Q90|x|)`; DTE pooling only for o_greek and o_md5. F, O, C = (F+O)/2; overall twelfths 2,2,1,1,2,1,1,1,1. Pressure, MagnitudeAgreement, SignConsensus as specified. Strict complete case: no renormalisation, no eight-metric fallback, missing = null, never zero. No thresholds or recommendations anywhere.

## 3. Options Enriched Dir findings
- Parity oracle (research dataset, 17 sessions): 3228 / 3011 / 2633 rows for 5/10/20 bars; raw, numerator, denominator and presence all match 100%; zero mismatches either way.
- Native production-row parity (C# test): 5- and 10-bar renumbered windows equal production rows for all nine metrics; 20-bar additivity (sum of two 10-bar halves) and an independent contract-row sum both pass. The 20-bar parity check is therefore done before the window is exposed.
- Observation counts (enriched alone): 3073 / 2784 / 2316 for 5/10/20, 17 sessions.
- Coverage vs eight-metric: strict-complete windows 3005/2695/2216 for both; zero coverage lost (3933 windows total).
- Redundancy: Spearman vs Options Greek Delta 0.87/0.89/0.89 (high, partly redundant); vs Options Activity 0.37/0.49/0.61; vs Futures Enriched 0.44/0.46/0.45.
- Composite effect, eight vs nine: composite correlation 0.989/0.991/0.993; directional disagreement 4.6%/4.2%/3.5%; Options-score direction disagreement 9.6%/10.3%/8.5%; futures score identical (max diff ~1e-14).
- Concerns: strong overlap with Greek Delta; per-session median ratio sign is mixed (8–9 of 17 sessions negative) — no sign bias or edge is asserted; Activity stays provisional.
- Calibration reference o_enriched Q90|x|: 15.1158 / 10.9774 / 7.4930 (global, 17 sessions).

## 4. Calibration identities
- v1 `market-state-calibration-17dev-v1`: unchanged. File sha256 `171bfa1066db146c93b9d55ff9e7bbd659d052eea971bcd48cffbe4519f6d4f7`, body sha256 `07f226535fbdfb43b8bbae97ccb5d6bc3150029de9c89dca0b5c96550043c835`.
- v2 `market-state-calibration-17dev-v2`: parent = v1; eight references copied unchanged; added o_enriched. File sha256 `bfebf57337d7900ef1fb3c002935db01597f7162fb6432905bc1b2f84e87892e` (verified identical to the copy packaged in the library); body sha256 begins `964eeb940c41`. v2 rejects the eight-metric artifact; the session pin refuses a mid-session artifact change.
- Enriched support provenance file sha256 `7a47bad2eb6978179c63e4eecbffb8a185df1ad0a8c6c971ac44492b638e3496`; mask `a3bd9e1d…`; dataset manifest `0d49f1d1…`.

## 5. Architecture
Dashboard-hosted `BackgroundService` (`MarketStateService`) reads persisted completed-bar publications through bounded range queries. Notifications are wake-ups only; every cycle reconciles against persisted rows. Bars settle for `SettleSeconds` before use; later growth becomes a corrected revision. Causal eligibility mirrors research rules v2 (receipt gaps >5 s, catch-up bar, 15:30/09:30 handling, zero-duration and multi-bar events, unverified publications, missing bars, restart without receipts). DTE = calendar days to the actual weekly expiry, failing closed.
Persistence: daily append-only JSONL `D:\NiftySignal\research\MarketState\yyyy-MM-dd\scores.jsonl` plus `session.json` (pin). Content hash excludes id, revision, origin, build id and write time; duplicates are no-ops; changed content = new revision (`corrected`); published >90 s before first evaluation = `recovered` (never shown as live). A torn tail is ignored and trimmed. The writer is a bounded channel: a full queue drops and counts; I/O failure is retried and surfaced as health. Disabled by default (`MarketState:Enabled=false`).

## 6. Dashboard
Page "Market State" labelled "Shadow Only". Fixed ±100 axis, gaps for unavailable windows, detail panel with all nine metrics grouped Futures/Options (raw, reference, weight, contribution), Activity marked provisional, Pressure/MagnitudeAgreement/SignConsensus on 0–100. Health states: warm-up, available, unavailable, stale, interrupted, recovery, calibration failure, persistence failure.
Screenshots (FIXTURE data, labelled as such on screen): `screenshot_01_main_view_FIXTURE.jpg`, `screenshot_02_unavailable_window_detail_FIXTURE.jpg`, `screenshot_03_corrected_revision_nine_metric_detail_FIXTURE.jpg`.

## 7. Sample records (synthetic)
In this folder: `sample_available_record.json`, `sample_unavailable_record.json`, `sample_original_before_correction.json`, `sample_corrected_revision.json`, `sample_recovered_record.json`, `sample_session_meta.json`, `fixture_journal_scores.jsonl`, `fixture_journal_session.json`.

## 8. Tests (run directly; the PowerShell validation wrapper was not executed because the classifier denied it)
- Python research: 72 passed.
- Full C# `NiftySignal.Tests` (Release): 3515 passed, 213 skipped, 0 failed (includes Phase A execution-integrity regression tests and the new MarketState tests, with golden parity of 279 observations / 81 lookups at 1e-9).
- Research-filtered C# (research-wt): 104 passed, 0 failed.
- EvidenceTests: 3 passed.

## 9. Performance (synthetic, 400 bars x 3 windows)
Engine ingest per bar: p50 1.00 ms, p95 1.46, p99 1.94, max 2.53. 1200 records, ~2.9 KB each, 3.5 MB; heap delta 13.8 MB; 26 MB allocated; CPU 1.6 s total. Durable append with flush: p50 4.2 ms, p95 6.0, p99 7.1, max 9.4, on the writer thread, never on the bar path. A bar spans tens of seconds. No DB-backed baseline-vs-modified number exists because production DB access is off limits, so the read cost (two bounded range queries per 2 s poll cycle) is untested against live load.

## 10. Isolation evidence
The library references MarketSummary only, with no Host/Observer/Execution references. The service contains all errors; writer failures cannot propagate (tests: failing writer, full queue, I/O retry). Reads are bounded range queries, there are no PostgreSQL writes, and port 5433 was never touched.

## 11. Limitations and deviations
- Charts are inline SVG, not the existing Chart.js component (fixed axes and gaps needed, no CDN).
- No screenshots of calibration-failure or persistence-failure states (unit-tested only).
- Screenshots are fixture-driven, not real sessions.
- Greek boundary bar (e−n) is not part of window integrity (matches the research mask).
- Activity Dir is provisional; Enriched/Greek overlap is high.
- Only the 17 development sessions authorise calibration; 3 and 4 Dec were not used.
- Still open from earlier: user-run Phase A deployment steps; remove `phasea-src-5f33b21` after deployment.

## 12. Deployment and rollback
Deploy (after approval and merge): build Release; deploy the Dashboard only; in `appsettings.Local.json` set `MarketState:Enabled=true`, `ArtifactPath` to the shipped v2 JSON, `JournalRoot` `D:\NiftySignal\research\MarketState`; activate at a session boundary (before 09:15 IST), never mid-session. Verify the page shows Shadow Only, health goes warm-up then available, and `session.json` pin matches the v2 body hash.
Rollback: set `MarketState:Enabled=false` (or redeploy the previous Dashboard) and restart the Dashboard; journals are append-only research files and can stay. Host, Observer and Execution are unaffected either way.

## Operational limitation: successor-bar wait (accepted, documented 2026-12-05)
A bar is scored only after a LATER qualifying published bar proves its source-event group complete (`EventGroups.Closers`: strictly greater `LastSourceTickId` and later end time). The newest bar therefore waits for its successor, i.e. **up to one additional volume-bar** (tens of seconds to minutes with 13,650-volume bars) before its score becomes visible. After 15:30 IST + 120 s the last bar(s) are scored as `event_group_unproven` (unavailable) instead.
* **The reported ~770 ms latency EXCLUDES this wait.** It measures successor-publication committed -> score of the previous bar visible (poll-bound, p50 770 ms, p95 804 ms). End-to-end bar-close-to-score-visible = (time until the successor bar is published) + ~0.8 s. It is not yet measured on real data.
* No change to the completeness rule and no migration at this stage. Live shadow observation will measure the true bar-close-to-score-visible latency including this wait.
* Dashboard behaviour: the health strip shows `bar N closed HH:MM IST` for the latest SCORED bar (its source bar and close time), and the detail panel shows each record's source publication id, publication time and availability kind. It does **not** show the newest published-but-not-yet-scored bar or the current waiting time, and the per-window "latest" chips show the value without its bar number (they equal the header bar unless a window is unavailable). Reported as an observation only; not changed.
