# NSE Improvement Plan

Updated: 2026-12-05

Purpose: Finalized requirements and implementation decision log for Claude Code. All seven items are agreed; no additional items are pending. Implementation and validation are authorized by the user’s accompanying task; merge, push, deployment and live trading require separate approval.

| Item | Improvement | Status |
|---|---|---|
| 1 | Position grid totals | Agreed |
| 2 | AVG5 entry eligibility | Agreed; repository verification required |
| 3 | TOTAL_VOTE_5_OF_6 redesign | Agreed; repository verification required |
| 4 | Futures Depth Imbalance L5 inversion and summary grid alignment | Agreed |
| 5 | Combined voting and standalone futures depth paper strategies, with AVG5 variants | Agreed; repository verification required |
| 6 | Futures Activity/s entry filter | Agreed |
| 7 | Application reliability and observability | Agreed; root-cause investigation required |

## Item 1 — Position grid totals

### Agreed requirement
Add a Total row to both Current Positions and Today's Fully Closed Positions dashboard grids. Total every financially meaningful additive column; do not sum prices, averages or percentages.

### Implementation approach
- Inspect actual grid columns and existing position/accounting definitions before implementation.
- Aggregate monetary values, P&L, charges and quantities where applicable and meaningful. Do not sum incompatible units or unavailable data.
- Keep the footer visible during scrolling where supported by the grid.
- Recalculate when positions or relevant marks change, using existing authoritative accounting values rather than introducing competing P&L formulas.
- Use existing positive/negative/zero formatting. Show zero for known empty aggregates, not for missing or unknown accounting data.
- Avoid double counting partial exits, reopened positions and multiple fills.
- Keep this dashboard-only unless required data is unavailable; report any backend dependency before broadening scope.
- A combined daily P&L card is optional and not approved for this item.

### Acceptance criteria
- Both grids show an accurate Total row aligned with applicable columns.
- Non-additive columns remain blank or show a neutral placeholder.
- Totals refresh with underlying values and reconcile with existing accounting definitions.
- Tests cover empty grids, multiple positions, mixed positive/negative P&L and partial exits where applicable.

## Item 2 — AVG5 entry eligibility

### User-confirmed requirement
Remove fixed entry-validity time limits from every AVG5 strategy. AVG5 entry eligibility must depend on the corresponding original strategy actually being in an active trade. While that trade is active, continue evaluating the existing AVG5 price condition (AVG5 > LTP). The objective is to compare the profitability of original and AVG5 strategies without an arbitrary waiting timeout.

### Proposed implementation
- Audit all AVG5 variants, original-to-variant mappings, existing timeout settings, eligibility states and evaluation cadence before editing.
- Bind eligibility to the unique active original trade, not merely its strategy name or direction. Retain the original trade direction (CE/PE), but do not require the same contract. Select an eligible option using the existing ₹100–₹150 premium entry rule at AVG5 entry evaluation. Evaluate AVG5 and LTP for that selected contract; never compare metrics across contracts. Preserve existing strike selection and quote conventions; verify how candidate changes and warm-up are handled.
- While the original trade is active, continue waiting if AVG5 <= LTP; enter when AVG5 > LTP and existing mandatory entry/execution guards permit it.
- Do not enter if the original trade is no longer active. Cancel any pending eligibility when the original trade closes; handle exit/entry races and outstanding orders using existing execution safeguards.
- Allow at most one AVG5 entry per original trade; establish fresh eligibility for the next original trade. Preserve identity across restart/replay using existing durable state mechanisms where applicable.
- Preserve existing AVG5 calculation, data freshness checks, session cutoffs, risk controls and evaluation cadence unless separately agreed. Remove obsolete AVG5-specific timeout logic/configuration only after checking references and compatibility.
- Do not require that the original entry signal is still true once its position is active.
- Synchronize AVG5 strategy exits with the corresponding original trade exit (Approach A, approved). Exit the actual AVG5 contract, using its own executable quote and normal execution safeguards. Original closure cancels pending AVG5 entries and triggers closure of any active paired AVG5 position. Preserve mandatory protective/risk exits and record any resulting exit divergence; do not suppress safety controls.

### Comparison requirements (proposed)
Compare matched original/AVG5 trade pairs, entry time and price, entry delay, realized net P&L and differences; also report original trades for which AVG5 never entered and overall strategy-level P&L. Evaluate with consistent quantity assumptions and executable prices/costs where available. A delayed AVG5 entry is not necessarily cheaper than the original entry. Since contracts can differ, record both contract identities, strikes, expiries, quantities and actual exit times; report contract-selection differences as a confounding variable. This measures the combined effect of delayed entry and permitted contract selection, not isolated entry timing. Include unmatched trades in overall strategy results.

### Acceptance criteria
- Every AVG5 variant can enter after its former timeout if the corresponding original trade is still active and all required conditions pass.
- No AVG5 entry when the original trade is absent or closed; pending state is cancelled on original closure.
- No duplicate AVG5 entry for the same original trade, including restart/replay where applicable.
- New original trades establish independent eligibility; direction is retained and the AVG5 contract satisfies the existing ₹100–₹150 selection rule, including when it differs from the original contract.
- Original exit triggers the paired AVG5 exit regardless of contract identity; pending entries are cancelled. Test synchronized exit, failed or delayed fills, different contracts, and mandatory protective exits.
- Existing session cutoffs and execution safeguards still apply.
- Regression tests cover immediate qualification, delayed qualification, never qualifying, parent exit before qualification, successive trades, and entry/exit races.

### Repository verification before implementation
Verify current AVG5 evaluation cadence, exact formula, variant mapping, contract-selection logic, premium quote convention, protective exits and position lifecycle. No code inspection has yet been performed for these items. The precise handling of candidate changes must follow existing semantics or be raised for review if ambiguous.

## Item 3 — TOTAL_VOTE_5_OF_6 redesign

### Agreed requirement
Replace the entry conditions of the existing TOTAL_VOTE_5_OF_6 strategy in place, including its corresponding AVG5 variant. Do not create OPTIONS_VOTE_5_OF_6 or retain a separate running baseline strategy. Preserve historical trade records and identify the implementation revision/change boundary so pre-change and post-change results are distinguishable.

| Metric family | 5 bars | 10 bars |
|---|---|---|
| Options Price Dir | Yes | Yes |
| Enriched Dir | Yes | Yes |
| OI Dir | Yes | No |
| Delta Chg% Dir | Yes | Yes |
| Activity Dir | Yes | No |
| OFI5 Dir | Yes | Yes |

Depth L5 Dir is explicitly deferred pending further live observation. Remove MicroDev from this strategy's entry voting, not from shared metrics or dashboard. Do not add other voting metrics or weights.

### Agreed implementation approach
- Approach B: equal metric-family voting, six families and ten observations. A dual-window family contributes one CE or PE vote only if both windows agree directionally; otherwise it abstains. A single-window family uses its 5-bar direction. Neutral observations abstain; missing/stale inputs follow existing data-quality guards and never fabricate votes.
- Entry requires at least five of six families voting for the same direction, subject to existing entry/execution guards. Do not reduce the denominator when a family abstains.
- Reuse authoritative completed-bar ATM grid directions, including existing basket, warm-up, freshness and sign conventions. Do not implement divergent formulas.
- Keep existing strategy identities and replace entry voting in place. Preserve existing exit logic, risk controls, option selection and session policy unless separately agreed. If voting is shared with exits, inspect and preserve exit semantics; flag any necessary change for review. AVG5 counterpart follows Item 2, including synchronized exits and parent-trade eligibility.
- The user's hypothesis is that the new strategy will outperform the old one. This is not yet established. Recommended validation: chronological replay with fixed 13,650 futures-volume bars, executable option prices and costs where available, comparing old revision versus new revision on identical sessions without running a separate baseline strategy in production. Report net P&L, trade counts, drawdown and missed trades. Use held-out sessions where possible; do not optimize thresholds on observed sessions.

### Acceptance criteria
- Each directional input matches the authoritative ATM dashboard source at completed-bar time; test CE/PE agreement, window conflict, neutral/missing/stale inputs, 4/6 versus 5/6 versus 6/6, warm-up and no lookahead.
- MicroDev and Depth L5 Dir do not contribute to the new entry vote. No additional production strategy is registered.
- Existing lifecycle and guards remain intact; AVG5 behavior complies with Item 2. Historical records remain intact and the change boundary is identifiable.

### Repository verification before implementation
Confirm exact metric sources, strategy and AVG5 identifiers, entry/exit predicate sharing, and current lifecycle. No repository inspection or backtest has been performed. Performance superiority remains an unvalidated hypothesis.


## Item 4 — Futures Depth Imbalance L5 inversion and summary grid alignment

### User-confirmed requirement
Invert the displayed Futures Depth Imb L5 values and color cells according to the inverted sign. The user observes inverse behavior during live monitoring. Correct excessive column width and align summary grid columns properly. Reference: December 4, 2026 dashboard FiveBars snapshot, completed bar 341.

### Proposed implementation
- Apply display = -raw to Futures Depth Imb L5 only, including its associated signed percentage, across all displayed windows. Preserve null/unavailable values, zero, coverage, freshness and quality metadata. Avoid negative zero and double inversion.
- Determine cell colors from the inverted displayed direction using existing styling and quality guards. Rename header Depth Imb L5 (Inv); update the Market Summary legend to disclose this display convention.
- Keep raw metric calculations, stored values, research exports and strategy inputs unchanged. Do not invert options Depth L5 Dir or other metrics. This presentation-only scope is approved for existing consumers; Item 5 explicitly introduces new strategy consumers using the inverted sign. Live dashboard and pinned/Telegram dashboard snapshots should use the same presentation convention.
- Inspect actual grid CSS, table layout and cell templates to identify why the futures depth column is oversized; long coverage/freshness annotations are a suspected contributor, not a verified root cause.
- Standardize numerical column widths, header/cell alignment and right-aligned numeric values across Futures Summary and all three options TOTAL Summary grids (ITM-shifted, ATM, OTM-shifted). Use shared column sizing where appropriate; align corresponding columns across the three options grids. Allow Window/Coverage and other genuinely different column types suitable widths rather than forcing every column to equal width.
- Keep essential coverage/freshness annotations legible in live and static Telegram snapshots; use compact secondary text and optional tooltips without hiding essential information or widening columns unpredictably. Preserve all metrics, windows and data semantics.

### Acceptance criteria
- Positive, negative, zero and unavailable raw futures depth values render correctly; associated signed percentages and cell colors agree with the inverted display. Test every displayed window, partial coverage and stale/unavailable values.
- No change to options depth display, raw calculations, historical data or strategy input semantics. No double inversion.
- Futures depth column no longer disproportionately wide; numerical columns have consistent sizing and corresponding options columns align. Verify at supported viewport widths and in actual pinned/Telegram captures, including long annotations and large values. No clipping or overlap that hides essential information.
- Existing dashboard data and snapshot functionality remain intact.

### Verification and limitations
No repository/CSS inspection or empirical inverse-predictiveness study has been performed. Claude must confirm existing sign conventions, formatting paths and snapshot layout before editing. User approved the proposed presentation-only scope, header name and layout approach.


## Item 5 — Two additional paper strategies and their AVG5 variants

### User-confirmed intent
Add two original paper-trading strategies and one AVG5 counterpart for each (four additional strategies). First strategy requires seven of nine futures/options metric families agreeing directionally. Second strategy uses only inverted Futures Depth Imb L5, with both 5- and 10-bar windows positive for bullish entry or both negative for bearish entry. No live order routing. Existing strategies remain intact except separately approved changes.

### Proposed strategy A: FUT_OPT_VOTE_7_OF_9

| Source | Metric family | 5 bars | 10 bars |
|---|---|---|---|
| Futures | Enriched Δ | Yes | Yes |
| Futures | Depth Imb L5 (Inv) | Yes | Yes |
| Futures | OFI5 | Yes | Yes |
| ATM options | Price Dir | Yes | Yes |
| ATM options | Delta Chg% Dir | Yes | Yes |
| ATM options | Enriched Dir | Yes | Yes |
| ATM options | OFI5 Dir | Yes | Yes |
| ATM options | OI Dir | Yes | No |
| ATM options | Activity Dir | Yes | No |

Proposed family voting follows Item 3: one vote per family; both windows must agree for dual-window families. Seven or more CE/bullish votes trigger CE eligibility, seven or more PE/bearish votes trigger PE eligibility. Abstentions do not reduce the denominator. Use the window selection in the table. Use authoritative completed-bar metrics and existing sign conventions, including OI direction; explicitly negate raw futures depth once. Missing/stale or insufficient inputs must never manufacture votes; retain mandatory quality gates. Directional exit/switch: retain the open position regardless of loss of supporting votes, neutral votes or insufficient opposite votes. Exit CE only when at least seven families confirm PE; exit PE only when at least seven families confirm CE. Mandatory protective exits and session controls override this rule. On confirmed reversal, close the existing position before opening the opposite direction, subject to existing execution, entry and trade-limit guards. Do not require a separate lower holding threshold.

### Proposed strategy B: FUT_DEPTH_L5_5_10
Use raw completed-bar futures depth values negated exactly once for each window. Both inverted values strictly positive => buy CE; both strictly negative => buy PE. Mixed signs, zero, unavailable or invalid data => no new entry. Directional exit: hold through mixed signs or zero; exit when both valid windows reverse against the held direction. Mandatory protective exits and existing data-quality controls override holding. On confirmed reversal, close the existing position before opening the opposite direction, subject to existing execution and entry guards. Same-bar switching is permitted only if supported safely by the existing engine; do not assume fills.

### Common implementation
- Four proposed identities: FUT_OPT_VOTE_7_OF_9, FUT_OPT_VOTE_7_OF_9_AVG5, FUT_DEPTH_L5_5_10, FUT_DEPTH_L5_5_10_AVG5; verify naming conventions in repo.
- Paper only; buy CE for bullish, PE for bearish (not futures shorts or option writing). Existing ₹100–₹150 premium selection, quantity policy, session/risk controls and completed 13,650-volume bar clock apply. AVG5 variants follow Item 2 including distinct permitted contracts, parent trade identity and synchronized exit.
- Item 4 remains display-only for existing strategies; these new strategies explicitly consume inverted futures depth from the raw authoritative metric, not formatted dashboard text. Do not globally mutate raw metrics or double-invert.
- Reuse existing engine lifecycle, persistence, dashboard and paper trade reporting; verify strategy isolation and capacity. Log votes, raw/inverted depth, entry/exit reasons and parent pairing. No tuning based on a single observed day.

### Acceptance criteria
Test 6/9 vs 7/9 vs 9/9, both directions, dual-window conflict, neutral and missing/stale inputs, exact sign inversion, warm-up and completed-bar availability. Test standalone depth with all sign combinations and zero/missing inputs; test holding with 0–6 opposite votes and reversal at 7–9 opposite votes, mixed/zero depth holding, confirmed depth reversal, synchronized AVG5 exit, close-before-open sequencing, failed exits and mandatory safety overrides. Verify four independent paper strategy registrations, no live routing, existing strategy behavior unchanged, and AVG5 pairing per Item 2. Compare chronological paper/replay results with net P&L, drawdown, trade counts, holding time and matched/unmatched AVG5 trades. No performance advantage established.

### Pending decisions
User confirmed opposite-direction-only switching. The previously proposed rolling windows are retained as the working specification. Mandatory safety exits remain unchanged. Verify reversal sequencing, trade limits, data-quality handling and existing engine behavior before implementation; no repository inspection has been performed.

## Item 6 — Futures Activity/s entry filter (agreed)

### Intent
Avoid new paper-trade entries in low-activity markets. User proposes blocking when 5-bar futures Activity/s <130 or below the 100-bar (or day) baseline.

### Agreed implementation approach
- Use completed-bar futures Activity/s, not options Activity Dir. Reuse authoritative dashboard calculation and units; verify denominator, coverage and freshness in repository.
- Proposed entry gate: Activity5 >= max(130, 0.70 * Activity100). Both thresholds configurable. The 70% ratio and 130 floor are unvalidated hypotheses, not optimized values. Prefer 100-bar over day baseline for adaptation; compare the user's stricter 100% ratio in chronological replay.
- Before 100 completed bars, propose absolute floor only, subject to existing warm-up and valid 5-bar inputs; once 100 bars exist, invalid/stale baseline blocks entry rather than silently bypassing it. No prior-session mixing.
- Apply to new entries across paper strategies, including actual AVG5 entry and reversal re-entry; never block protective, scheduled, synchronized or confirmed-opposite exits. If reversal exit occurs but activity blocks new entry, remain flat and use existing signal re-evaluation rules. Pending AVG5 remains eligible while parent is active, subject to Item 2 and all entry guards.
- Evaluate at completed-bar time; log values, threshold, coverage, result and blocked signal reason. Preserve raw metrics and other strategy conditions. No live routing changes.
- Test equality, low absolute activity, low relative activity, warm-up, missing/stale data, session resets, reversal and AVG5 lifecycle. Replay no filter vs absolute-only vs 70% vs 100% ratio; report net P&L, drawdown, blocked trades, holding time and missed profitable trades. No claim of edge before validation.

### Final decision and Boolean clarification
User approved the explicit entry expression `activity5 >= 130 && activity5 >= activity100 * 0.70`, the early-session fallback, configurable thresholds, common paper-entry guard and exit exemptions. Use this expression as the implementation specification. Its equivalent blocking expression is `activity5 < 130 || activity5 < activity100 * 0.70` for valid inputs. The user's separate suggestion of AND in the original blocking expression is not logically equivalent to the explicitly approved entry expression; do not implement it as a second rule. Before 100 completed bars use only the absolute floor, with existing warm-up and quality guards. Defaults: Enabled=true, CurrentWindowBars=5, BaselineWindowBars=100, MinimumActivityPerSecond=130, MinimumRelativeActivityRatio=0.70. No repository inspection or replay performed.


## Item 7 — Application reliability and observability (agreed)

### Objective and user decisions
Address all seven audit findings from the December 3–4, 2026 logs. Target zero unresolved defects and zero unexpected application errors/fatal events before enabling live trading. Do not achieve this by suppressing genuine errors, downgrading safety alarms or hiding failed work. Execution service must start at 09:25 IST rather than 09:30/09:31; preserve existing entry eligibility, no premature orders. Prioritize this reliability work before deploying new paper strategies. No live trading authorization is granted.

### 7.1 Execution protection incidents (P0 investigation)
December 4 dashboard reported ProtectionOutstanding at 09:53:26.912 (2 paper positions) and 13:27:26.692 (4); each returned to Healthy about five seconds later. Identify position/strategy IDs, action types, quote availability, request/fill/exit lifecycle, retry and reconciliation results. Establish whether the transitions are expected transient states or genuine failures; prove safety invariant and actual resolution rather than relying on heartbeat recovery. Fix confirmed faults and test delayed quotes/fills, retry, failures and restart/recovery. Preserve actionable alerts.

### 7.2 Missing trading.runs relation (P1)
Repeated SQLSTATE 42P01 from PaperLiveDataService (line 87), AdaptiveResearchService (281), ToastHost (51), and ledger-dependent workflows. Determine authoritative current ledger, effective connection targets, schema/migration ownership and legacy readers. Migrate or replace obsolete readers only as justified by evidence. Do not create dummy tables or discard historical data. Verify notifications, research ledger and trade-event screenshot reads against actual executions. Stop permanent-error retry storms; preserve explicit unavailable state and actionable diagnostics.

### 7.3 Historical screenshot failures (P1)
Repeated historical jobs (e.g. 49/session70/bar241 and 52/session70/bar256) fail because required summary-futures grid does not render. Identify renderer/data/readiness root cause, including historical date/session selection. Fix capture correctness and bounded retries/backoff, terminal failure and manual recovery; ensure failed historical jobs cannot starve current jobs. Preserve evidence and avoid silently dropping work or falsely marking uploads complete. Verify actual screenshots and delivery; distinguish adaptive screenshot workflow from Telegram.

### 7.4 Top-5 depth availability (P1)
December 4 15:25:36 session76/bar320: all twelve Top-5 cells across futures and three options grids became unavailable, recovered at bar321 around 15:25:43.817. Investigate shared ingestion, sidecar persistence, notification ordering, raw tick range and session finalization. Verify coverage, freshness and atomic completed-bar publication; no invalid/unavailable value may manufacture a strategy vote. Reproduce incident or explain with evidence; test end-of-session and delayed persistence. Preserve raw metric definitions and agreed inversion scope.

### 7.5 Runtime logging (P1)
Uploaded Host, Observer and Execution files contain startup identity only; locate existing runtime sinks before changing configuration. Ensure persistent structured rolling runtime logs for all four apps, with build/session/bar/strategy/position correlation where applicable; cover connectivity, gaps, processing, execution/protection, persistence and shutdown. Avoid per-tick noise and secrets. Verify log retention, rotation and disk usage. Collect complete runtime logs for acceptance testing.

### 7.6 Execution startup and monitoring lifecycle (P2)
Set actual scheduler/service launch to 09:25 IST on trading days; verify timezone and deployment configuration. At 09:16 dashboard currently declares Silent fatal although execution startup is scheduled later. Align monitor with new expected start, explicit awaiting-start state, bounded startup grace and fresh same-session heartbeat; do not treat stale previous-session health as ready. Alert if startup/readiness deadline missed, heartbeat stalls or protection is unresolved; do not mask open positions outside hours. Aim for readiness before 09:30; block entries if not ready; preserve existing trade window, exit controls and shutdown schedule. Test normal startup, missed start, slow startup, crash, restart, prior-session heartbeat and holiday/outside-hours handling. Exact grace duration to be justified by observed startup timing and existing rules.

### 7.7 HTTPS and repeated error logging (P3)
Inspect localhost HTTP/reverse-proxy/TLS deployment and correct HTTPS redirect configuration without weakening security. Fix root causes of repeated errors first; use appropriate bounded retries and structured rate-limited duplicate diagnostics with counts and recovery events. Do not globally suppress EF errors or fatal/protection warnings.

### Acceptance and live-readiness gate
- Document root cause, code/config change and regression evidence for each of 7.1–7.7; no known issue left unresolved or merely hidden.
- Full existing regression suite passes; targeted replay and failure injection cover execution protection, ledger reads, depth integrity, screenshots and session lifecycle.
- Verify actual 09:25 IST launch and readiness before first permitted entry; no false startup fatal and genuine missed startup still alerts.
- Zero unexpected ERR/FTL events in normal full-session paper operation across all four runtime logs, zero unresolved protective actions, no missing required data/ledger records and no stuck screenshot jobs; expected deliberately injected faults must remain visible and be handled safely.
- Recommend at least five consecutive complete paper-trading sessions after fixes, restarting validation after material fixes; this duration is a proposed acceptance policy, not yet user-approved. Review daily reconciliation and full logs; zero errors is necessary but not sufficient for live trading. Explicit separate live-readiness review and authorization required.

### Limitations
Audit is based on uploaded dashboard and backend startup logs; complete backend runtime logs, repository and deployed scheduler/configuration have not been inspected. Root causes, fixes and live readiness are not yet established. No code or deployment changes made.

## Final implementation and validation agreement (2026-12-05)

- All seven items are finalized; the earlier estimate of ten items is superseded.
- Implement targeted fixes in one coordinated isolated branch. Inspect repository and deployment configuration first; establish root causes for all seven reliability sub-items. Preserve correctness, reliability, performance and unrelated behavior.
- Use focused compilation and regression checks during implementation as needed; do not comprehensively rebuild and validate all four apps after each fix. After all seven items are implemented, run consolidated Release builds, applicable full regression suite, integration, replay, fault-injection, rendered UI and performance validation. Retest fixes and validate the final revision.
- Record exact test results, root causes, changed files/configurations, performance evidence, unresolved issues and deployment/rollback requirements. Do not claim tests or operational checks that were not performed.
- Zero unexpected ERR/FTL and zero unresolved known defects remain pre-live targets. Multi-session paper acceptance is separate from code validation; five consecutive sessions remains a recommendation.
- Do not merge, push, deploy or enable live trading without separate approval.
