# Composite Market State V1 — Targeted Final Review and Reliability Closure (2026-12-05)

SHADOW ONLY. Nothing committed, merged, pushed or deployed. Production DB (5433) never touched; no sealed sessions; no full tick replay; no edge claim. Worktree `C:\Users\user\NiftySignal-work\consolidation-20261205\market-state-wt`, branch `feature/market-state-live-v1`, base `5f33b21`, all changes uncommitted. Evidence folder: `...\market-state-v1-evidence\closure\` (this file's folder).

Note: the PowerShell validation wrapper was not run (classifier denied it earlier); the equivalent `dotnet test` / `python -m unittest` commands were run directly.

## 1. Disposition, issue by issue
| Item | Status | Summary |
|---|---|---|
| P0-1 mandatory persistence | CLOSED | Bounded queue; `TryEnqueue` returns a sequence or refuses (never silently drops). Accepted records are retried forever with backoff. `DurableSeq` = explicit ack. Engine computes, enqueues, commits `_latest` only if accepted; shows a record only when durable AND a publication marker exists; checkpoint advances only after `WaitDurableAsync`. Journal failing or queue full → fail closed up front (nothing computed, bar not registered, health `PersistenceFailure`). Journal `Append` is idempotent by RecordId, so dedup never suppresses a retry (`_uncommitted` bars bypass the duplicate shortcut). |
| P0-2 provenance | CLOSED | Schema 2 (below). `*Utc` fields are real UTC with `Z`. Empty `key` object removed (`[JsonIgnore]`). Event order documented in `ShadowRecord.cs`. |
| P0-3 live vs recovered | CLOSED | Origin decided by continuity of observation, never age alone (rules below). |
| P0-4 multi-bar causality | CLOSED, provable in current data | Completeness is *proven*, not timed (below). Smallest further change if wanted: an Observer publication-row "event-last-bar" marker (needs a migration; not authorized, not needed). |
| P1-5 Greek baseline | CLOSED (tests + documented behaviour, no research change) | Below. |
| P1-6 dashboard | CLOSED | F/O history chart, revision inspector, 4 new screenshots. |
| P1-7 DB-backed perf | CLOSED; **found and fixed a real production bug** | Below. |
| 8 production definition / artifact | CLOSED | Below. |
| 9 repo / deployment readiness | CLOSED | Below. |
| 10 validation | CLOSED | Below. |

## 2. Bug found by the DB-backed run (not caught by any earlier test)
`MarketStateService.ReadReceiptsAsync` passed a `+05:30` `DateTimeOffset` as a query parameter. Npgsql refuses non-UTC offsets, so **every cycle would have failed against a real PostgreSQL** ("cycle failed: ArgumentException…"); in-memory tests could not see it. Fixed (`.ToUniversalTime()`), and `MarketStatePerfDbTests` now asserts no "cycle failed" and records > 0 (PG-gated regression). A second finding, an idle-polling inefficiency, is in §7.
Also fixed earlier in this cycle: `ArtifactBodySha256[..12]` threw (HTTP 500) on the calibration-failure view ("(none)"); fixed with `Short()`; verified by screenshot only, no automated rendering test exists (limitation).

## 3. Files changed (all uncommitted)
Modified (existing): `Dashboard/Components/Pages/Home.razor` (nav link), `Dashboard.csproj`, `Program.cs` (+5), `Services/AdaptiveObserverDataService.cs` (+87, additive read methods only), `wwwroot/app.css` (+67), `NiftySignal.Tests.csproj`, `NiftySignal.slnx`.
New: `NiftySignal.MarketState/` (ShadowRecord, ShadowJournal incl. ShadowWriter, MarketStateEngine, ObservationContinuity, Integrity incl. EventGroups, calibration artifact v2, calculators), `Dashboard/Services/MarketState/` (MarketStateService, Options, Store), `Dashboard/Components/Pages/MarketState.razor`, `NiftySignal.Tests/MarketState/` (ArtifactTests, ClosureTests, EngineTests, EvidenceTests, GoldenParityTests, IntegrityTests, JournalTests, WindowInputTests, **MarketStatePerfDbTests**).
No change to Host, Observer, ObserverRuntime, Persistence, MarketSummary, Execution, Phase A files, migrations, or any production formula.

## 4. Final persistence schema (schema 2, `scores.jsonl`, append-only; `session.json` pin; `publications.jsonl` markers)
Identity: recordId `{date}:{bar}:{window}:r{rev}`, schemaVersion=2, sessionDate, barSeq, windowBars, revision, origin, rootOrigin, recoveryReason, supersedes.
Source: sourcePublicationId (`{sessionId}:{barSeq}`), sourceBarRowId, sourceFingerprint, sourceVerified, sourceLastTickId, sourceEventGroupProven, sourcePublishedAtUtc, sourceAvailabilityKind (`observed` / `reconstructed` / `unknown` — never fabricated; missing is explicit null), sourceFirstSeenUtc.
Times: barStartAvailableAtUtc, barEndAvailableAtUtc, computedAtUtc, persistedAtUtc (stamped by the journal at the durable append), plus the publication marker `publishedAtUtc` in `publications.jsonl`.
Build: artifactId, artifactBodySha256, artifactFileSha256, methodologyId, buildId, dataSource (`observer_database` | `fixture`; the pin refuses a mismatch; fixture journals live only under a separate temp root).
Content: metrics, futures, options, composite, pressure, magnitudeAgreement, signConsensus, reasons, cleanRun, contentHash (scoring content only).
**Event order**: source published → service first sees → computed → durable append acked (persistedAtUtc) → publication marker → Dashboard view. If the marker write fails the record is withheld.

## 5. Live / recovered / corrected rules
* `observed_live`: first evaluation inside an unbroken chain of successful cycles started by this service; the bar was published after the chain began.
* `recovered`: bar published before the chain started (startup_reconciliation, includes a restart under 90 s), after a cycle failure (service_outage), or after a journal failure (persistence_outage). Age (>90 s from scorable time) is supplementary only (`age_over_threshold`). Backfill = `historical_backfill`. Recovered is never shown as live, regardless of age.
* `corrected`: any later revision of an existing key; `rootOrigin` keeps r0's origin, `supersedes` names the previous revision; original lines never rewritten; view offers Latest / Original r0.
* Repeated recovery creates no false live records (dedup by content hash; existing keys never become new `observed_live`). Fixture data carries dataSource=`fixture` and a FIXTURE banner.
Tests: `LiveRecoveredClassificationTests` (short restart, outage, persistence outage, repeated recovery, age-only, correction), 98 MarketState tests at the time of the last filtered run, all passing.

## 6. Multi-bar causality (P0-4)
Evidence: `EventGroups.IsClosedBy` / `Closers` (Integrity.cs): a bar is proven alone only when a later *published* bar has a strictly greater `LastSourceTickId` and later end time. Publication is in bar order; the newest bar waits for its successor; there is no settle timer (`SettleSeconds` removed). After 15:30 IST + 120 s grace, unproven bars are ingested with reason `event_group_unproven` (unavailable), never as ordinary bars. Test: first bar of a multi-bar event with a delay far above the old settle value stays unscored until the closer exists (`EventGroupAndSilenceTests`). Ongoing futures silence: `ReceiptGapTracker.SilentNow`, evaluated every cycle in `PublishView`, so Interrupted appears without a new bar or tick (tested; also seen live in the DB run: state `Interrupted` once ticks stopped).

## 7. DB-backed performance (scratch PostgreSQL 18.4, loopback 55432, disposable databases dropped afterwards)
Files: `dbperf\db_perf_report.md`, `dbperf\db_perf_plans.md`. Seeded by the Observer's own recovery + publisher from synthetic ticks (real migrations; Ticks DB via EnsureCreated), 68 bars, 15 strikes × CE/PE, **no depth-5 rows, 130-volume bars, same-machine cluster, service clock shifted to model 10:00 IST**; indicative, not a production forecast. SQL and connection lifetime inspected: one short-lived context per read (pooled), bounded range queries, no writes to PostgreSQL, no new indexes, no schema change.
* Baseline: disabled = 0 queries. Existing Home snapshot read: p50 5.5 ms, ~17 statements/call.
* Start-up backfill (68 bars): first full view (201 records, all `recovered`) in ~1.3 s; 34 statements, 8 ms DB time.
* Idle polling, 30 s at 1 s poll: **before fix 493 statements, 153 ms DB, 5.2% of a core; after fix 133 statements (4.4/s), 13 ms DB, 3.4%**. Evidence-driven change: the newest unclosed bar was re-read with its 40-bar window on every poll. Now work runs only for a new publication, the 20 s recheck, a held/blocked batch, or session close with an unproven tail (`_seenPubThrough`, `_retry`). No new index, no other optimisation.
* Live bars (12): publication committed → score visible p50 770 ms, p95 804 ms (poll-bound; the Observer wake-up shortens it); all 39 records of the live bars `observed_live`. Persistence ack (computed→durable) p50 15.5 ms, p95 27 ms. Journal append with flush p50 4.3 ms, p99 7.6 ms (writer thread). Engine ingest p50 1.1 ms, p99 1.9 ms. `store.View` read p99 0.0007 ms (page never touches a DB).
* Correction burst (20 bars changed at once): 117 revisions in the next 20 s recheck, 8 ms DB time, 391–750 ms CPU; reverting produced 117 more; originals intact.
* Persistence failure (journal file locked 36 s while the Observer kept publishing to bar 166): health `PersistenceFailure`, nothing new visible or marked published, service-only DB cost in a quiet 10 s window 170 statements / 124 ms; after release the view caught up to bar 165 in ~2.4 s, backlog labelled `recovered/persistence_outage` (249) and 3 `observed_live`; journal 729 lines, 729 distinct ids, 0 torn lines, every record has persistedAtUtc; **615 publication markers, 0 without a durable record** (every published observation is durable).
* Plans: all statements use index scans on SessionId/BarSeq composite indexes except `adaptive_strike_attestation` (seq scan on a tiny table; existing Observer-data query, left as is).
* Not measured: depth-5 query cost, production-size tables, a real 13,650-volume session, VM hardware.

## 8. Greek baseline (bar e−n) — P1-5
Tests in `GreekBaselineTests`: missing baseline row, invalid (DeltaEnd null/0), gap-affected, stale/incomplete, corrected after publication, 20-bar dependency range. Behaviour (production `GreekChangeCalculator`): a missing or invalid baseline excludes the contract → `o_greek` unavailable (`greek_delta_not_valid_for_every_contract`) → composite unavailable (strict, no renormalisation). A receipt gap in the baseline bar alone does not remove an otherwise clean window — consistent with the research mask; **no change made** (no proven defect). A late baseline row revises windows ending e..e+20. Not quantified: how often baseline contamination occurred in the research data.

## 9. Production definition, parity, artifact (item 8)
* Options Enriched: `WindowInputCalculator.cs` (`o_enriched`) over production `MarketSummary/OptionSummary.cs` (CE−PE net enriched aggressor delta over combined traded volume; positive = more call than put buying), orientation text in `Methodology.cs`.
* Tests (all passing): `Renumbered_window_equals_the_native_production_row` (5/10), `Twenty_bar_additive…sum_of_two_ten_bar_halves`, `Options_enriched_matches_an_independent_sum…5_10_20`, `Options_enriched_is_global_and_the_eight_references_equal_v1`, golden parity 279 observations / 81 lookups at 1e-9, v1 artifact rejected, tamper/weights/sign/dup/unauthorized rejected, v2 session immutability via the pin.
* Artifact v2 `market-state-calibration-17dev-v2.json`: file sha256 `bfebf57337d7900ef1fb3c002935db01597f7162fb6432905bc1b2f84e87892e` (repo copy = packaged Dashboard output copy), body sha256 `964eeb940c41a2ad1e8efa85e153679a1514f7ef54a1a5463e8cf6118af45d5f`, parent v1 (file `171bfa10…f4d7`, body `07f22653…c835`, unchanged). Research evidence in `D:\Projects\Research-data\nifty_research_v1\dev\research_phase2_nine_metric\`. Nine-metric methodology, weights, normalisation and the eight existing references unchanged; no v3.

## 10. Repo and deployment readiness (item 9)
* Research preserved: research-wt has its own pre-existing uncommitted files (untouched by this cycle); research-filtered tests 104 passed.
* Scope: no Host/Observer/ObserverRuntime/Persistence/MarketSummary/migration/Phase A change (`git diff 5f33b21` on those paths is empty). `NSE_Improvement_Plan.md` is not in the repo/worktree and was not touched.
* Phase A dependency: base `5f33b21` contains it; `IntegrityDatabaseTests` pass against the scratch cluster.
* Dashboard-only deployment is sufficient; no schema or formula change.

## 11. Validation (item 10)
* Default environment, full `NiftySignal.Tests` (Release): **3534 passed, 214 skipped, 0 failed**.
* Same suite with `NSE_ADAPTIVE_MIGRATION_TEST_DB` → scratch cluster: **3587 passed, 161 skipped, 0 failed** (adds the PG-gated Observer migration/integrity tests and the DB-backed Market State run).
* Research-filtered C# (research-wt): 104 passed. Python research: 72 passed. EvidenceTests: 3 passed (samples regenerated).
* **Skips (214 = 213 existing + 1 new)**, by reason from the trx: 128 `NSE_TRADING_TEST_DB` PostgreSQL trading tests; 51 `NSE_ADAPTIVE_MIGRATION_TEST_DB` adaptive migration; 27 `NSE_TRADING_TEST_DB` contract tests; 2 recorded-replay (NSE_RECORDED_SOURCE…); 2 scratch integrity (Phase A); 1 each: observer-freshness feed, execution-journal benchmark (NSE_MEMORY_BENCH), recorded V2 replay (NSE_V2_REPLAY_SOURCE). The 1 **new** skip is `MarketStatePerfDbTests` (env-gated; it ran and passed in the scratch run). The 53 adaptive/integrity ones ran in the second run; the ~161 remaining need the trading DB / recorded sources (not run; existing, unrelated to Market State).
* Mandatory behaviour untested: none within the PG-independent engine; limitations: no automated Razor rendering test; the Dashboard UI itself is verified by screenshots only.

## 12. Screenshots (FIXTURE, labelled on screen) — `closure\`
`screenshot_04_futures_options_history_divergence_FIXTURE.jpg`, `screenshot_05_original_vs_corrected_selection_FIXTURE.jpg`, `screenshot_06_persistence_failure_FIXTURE.jpg`, `screenshot_07_calibration_failure_FIXTURE.jpg` (calibration failure = v1 artifact refused as "unsupported schema"). Earlier screenshots 01–03 in the parent folder.

## 13. Sample JSON (`closure\samples\`)
`sample_original_before_correction.json` (observed_live, r0), `sample_recovered_record.json` (recovered / age_over_threshold, availability `reconstructed`; persistedAtUtc null because this sample is the in-memory record before the journal stamp), `sample_corrected_revision.json` (corrected r1, supersedes r0, rootOrigin observed_live), `sample_available_record.json`, `sample_unavailable_record.json`, `sample_session_meta.json`; real journal from the schema-2 fixture run in `fixture_main_journal\`. `sourcePublicationId`/`sourceFirstSeenUtc` are null in unit-test samples (no Observer source); the DB run populates them.

## 14. Deploy and rollback (Dashboard only, after approval and merge)
Deploy: build Release; deploy the Dashboard only; in `appsettings.Local.json` set `MarketState:Enabled=true`, `ArtifactPath` to the shipped v2 JSON, `JournalRoot` `D:\NiftySignal\research\MarketState`; activate before 09:15 IST, never mid-session. Verify: page shows Shadow Only; health warm-up → available; `session.json` pin body hash = `964eeb94…5d5f`, dataSource `observer_database`; `publications.jsonl` has no markers without a durable line.
Rollback: `MarketState:Enabled=false` (or redeploy previous Dashboard) and restart; journals are append-only research files and may stay. Host, Observer, Execution unaffected.

## 15. Limitations
Perf figures are synthetic, no depth-5, scratch cluster, small tables; live latency is poll-bound (≤1–2 s); a Razor rendering regression test is absent; Greek-baseline contamination in research data not quantified; Activity Dir remains provisional and Enriched/Greek overlap high; only the 17 authorised sessions calibrate; full-day behaviour with 13,650-volume bars and a real restart is unproven until a shadow session runs. Open from before: user-run Phase A deployment steps; remove `phasea-src-5f33b21` after deployment. Stopping here for owner review.

## Operational limitation: successor-bar wait (accepted, documented 2026-12-05)
A bar is scored only after a LATER qualifying published bar proves its source-event group complete (`EventGroups.Closers`: strictly greater `LastSourceTickId` and later end time). The newest bar therefore waits for its successor, i.e. **up to one additional volume-bar** (tens of seconds to minutes with 13,650-volume bars) before its score becomes visible. After 15:30 IST + 120 s the last bar(s) are scored as `event_group_unproven` (unavailable) instead.
* **The reported ~770 ms latency EXCLUDES this wait.** It measures successor-publication committed -> score of the previous bar visible (poll-bound, p50 770 ms, p95 804 ms). End-to-end bar-close-to-score-visible = (time until the successor bar is published) + ~0.8 s. It is not yet measured on real data.
* No change to the completeness rule and no migration at this stage. Live shadow observation will measure the true bar-close-to-score-visible latency including this wait.
* Dashboard behaviour: the health strip shows `bar N closed HH:MM IST` for the latest SCORED bar (its source bar and close time), and the detail panel shows each record's source publication id, publication time and availability kind. It does **not** show the newest published-but-not-yet-scored bar or the current waiting time, and the per-window "latest" chips show the value without its bar number (they equal the header bar unless a window is unavailable). Reported as an observation only; not changed.
