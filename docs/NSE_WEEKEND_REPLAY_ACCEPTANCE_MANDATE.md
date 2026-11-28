NiftySignal — Weekend End-to-End Acceptance Testing and Correctness Improvements
1. Objective
Prepare NiftySignal for reliable paper trading on Monday, 30 November 2026.
I want to replay recorded market ticks from PostgreSQL into NiftySignalHost as though they were arriving from the FlatTrade broker API.
I must be able to open the actual Dashboard and observe the entire system behaving as it would during a live market session.
In addition to the replay capability, implement the explicitly approved metric corrections and diagnostic logging requirements described below.
This is operational acceptance testing and correctness improvement. It is not an edge-finding exercise, strategy optimization or profitability backtest.
2. Repository and safety constraints
Current master:
`b8f5f70c9d55ce80e31fab185f00660b90f6171f`
Current release source identity:
`4e4d39876aca868c64c1f2f71f7c13a9b84089c5`
Working directory:
`D:\Projects\NSE-release-20261124`
Create a new feature branch from the latest master:
`feature/weekend-replay-acceptance`
Requirements:

* Preserve the existing certified master as the rollback baseline.
* Do not modify the original `D:\Projects\NSE` research directory.
* Do not connect to or modify the trading VM.
* Do not authenticate with FlatTrade.
* Do not send real Telegram notifications during replay.
* Do not place real orders under any circumstances.
* Do not modify the historical source database.
* Do not bypass previously denied permissions.
* Do not commit, merge, push or deploy without my approval.
* Do not introduce unrelated refactoring or feature enhancements.

I authorize implementation of the explicitly specified metric corrections, diagnostics and isolated replay tooling.
Investigate feasibility before implementing the replay architecture. If substantial changes to production ingestion or clock infrastructure are required, explain the impact and obtain approval before proceeding with those broader changes.
3. Full end-to-end market replay
Review and reuse existing infrastructure wherever possible:

* ITickSource
* BacktestTickSource
* FlatTradeTickSource
* MarketDataIngestionWorker
* HostReplayTests
* AdaptiveLivePerformance
* Existing simulated clocks
* Observer checkpoint certification tools
* Independent Observer and Execution services
* Dashboard and Telegram test infrastructure

The existing HostReplayTests target the earlier in-Host execution architecture. Do not treat passing that test alone as acceptance of the new independent Execution service.
Historical data
Start with 23 November 2026 from the read-only source database:
`niftysignal_vm_copy`
Use actual recorded:

* NIFTY futures
* NIFTY spot
* Weekly option contracts
* India VIX
* LTP, bid and ask
* Volume and OI
* Five-level depth
* Instrument metadata and actual expiry dates

Use the existing local scratch PostgreSQL environment where appropriate:
`127.0.0.1:54340`
All replay writes must go to isolated databases. Never recreate or drop databases on the historical source cluster.
If owner-assisted execution or authentication is required, provide exact commands for me to run.
Replay behaviour
Replay must:

1. Preserve causal tick availability and recorded arrival order.
2. Preserve original exchange timestamps and inter-instrument ordering.
3. Prevent future ticks from becoming visible before their replay availability time.
4. Preserve recorded instrument metadata, contract identity and expiry.
5. Use the production ingestion and persistence path wherever feasible.
6. Use actual production Observer calculations.
7. Use actual production Execution logic and the four approved strategy configurations.
8. Use the actual Dashboard.
9. Preserve fixed 13,650-unit futures volume bars.
10. Handle session warm-up, entry restrictions and end-of-day liquidation correctly.

Investigate a consistent simulated clock across all relevant processes.
Pay particular attention to:

* Historical session dates
* Market-hours gating
* Quote freshness
* Observer processing freshness
* Heartbeat age
* Checkpoint timing
* Order expiration
* DTE
* VIX
* Terminal liquidation
* Database timestamp queries

Do not change historical dates or expiry dates merely to make replay work over the weekend.
Prefer support for 1x, 2x, 5x and 10x replay speeds.
Accelerated replay must preserve causal correctness. Clearly distinguish simulated market-time latency from actual wall-clock processing performance. Use 1x replay for meaningful operational latency checks.
Do not disable freshness protection to make an accelerated replay appear successful.
Isolation
Use separate process configurations, scratch databases, local ports, logs and output directories.
Production connection strings and credentials must never be inherited accidentally.
Prefer a standalone replay harness or test-only adapter.
If the actual Host ingestion path cannot be reused without significant production changes, identify the limitation explicitly. A reduced-scope integration replay may be useful, but must not be reported as a full Host-to-Dashboard replay.
Provide simple PowerShell commands to start, stop and inspect the replay.
A visible REPLAY MODE indicator and simulated market time are desirable, provided they can be implemented without unnecessary production changes.
4. Depth L5, OFI5 and MicroDev5 correctness
I do not want unexplained empty Depth L5 values in any of the four top summary grids:

* Futures Summary
* Total Summary — ITM-shifted
* Total Summary — ATM
* Total Summary — OTM-shifted

Validate every existing accumulated window:

* 5 bars
* 10 bars
* 50 bars
* 100 bars
* Day

Mandatory depth semantics
Retain the approved event-based calculation.
Every distinct, coherent, eligible five-level depth event contributes to the accumulation.
Depth must not be weighted by elapsed time.
Do not manufacture observations, substitute other strikes, reinterpret historical sidecars or zero-fill unavailable data.
Preserve the existing OFI5 and MicroDev5 sign conventions.
Investigate empty Depth L5 values
The current option depth aggregation excludes an entire contract when any bar in the window lacks an attested row containing an eligible depth event.
Investigate whether this is the primary cause of frequent unavailable Depth L5 Direction values, especially in the longer windows.
Distinguish:

* A valid attested bar with no new distinct depth event
* Missing depth sidecar rows
* Unverified or withheld rows
* Invalid or incoherent order books
* No eligible depth evidence
* Missing contracts
* Insufficient completed bars
* Disabled Top-5 configuration
* Calculation, persistence or projection defects

A bar with no new distinct depth event is not necessarily equivalent to a missing or corrupt bar. Assess whether the existing eligibility requirement is appropriate for event-based aggregation.
If changing the coverage policy is necessary, explain the current and proposed semantics, quantify the impact using recorded data, and obtain approval before changing that policy.
Fix confirmed defects.
Diagnostics
Every unavailable Depth L5, OFI5 or MicroDev5 cell must have an understandable reason.
Provide sufficient diagnostics to trace the affected value through:

* Dashboard grid and window
* Session and completed bar sequence
* Basket and contract tokens
* Expected and contributing CE/PE contracts
* Expected and available sidecar rows
* Eligible event counts
* Excluded contracts and exclusion reasons
* Raw tick evidence

A genuine calculated zero must be distinguishable from unavailable data.
Expose the reason through the existing Dashboard coverage or tooltip mechanisms and write structured diagnostics to the relevant log when the condition appears or materially changes.
Avoid excessive repetitive logging.
5. Approved IV, Delta and Vega calculation changes
The current implementation in OptionSummary.cs uses aggregated changes divided by aggregated starting values. That is not the calculation I want.
Implement an arithmetic average of independently calculated percentage changes for individual strikes.
Apply this to all three option summary grids and every accumulated window.
Window boundaries
For completed bar B and an N-bar window, compare the same contract's value at the end of bar B-N with its value at the end of bar B.
The start value of the first included bar may be used only where it is verified to represent that same boundary.
For the Day window, use the actual session starting value.
Do not accumulate individual per-bar percentage changes.
Do not substitute another boundary or bridge unavailable endpoint values.
Use the exact same strike, expiry and contract token at both endpoints.
Each grid uses its existing five-strike basket, comprising five CE and five PE contracts.
IV
For each individual contract:
`IvChangePct = 100 × (CurrentIv - PreviousIv) / PreviousIv`
Example:
Previous IV = 13
Current IV = 13.5
IV change = +3.8461538%
Calculate this independently for all five CE and five PE strikes.
Then:
`IvDirectionPct = Average(CeIvChangePct) - Average(PeIvChangePct)`
Example:
CE individual changes: +3.846%, +5%, +2%, +4%, +1%.
PE individual changes: +1%, +2%, -1%, +3%, 0%.
Average CE = +3.1692%.
Average PE = +1%.
IV Direction = +2.1692 percentage points.
Delta
Use absolute Delta magnitude for both CE and PE.
`DeltaChangePct = 100 × (Abs(CurrentDelta) - Abs(PreviousDelta)) / Abs(PreviousDelta)`
Example:
CE Delta changes from 0.50 to 0.55.
CE change = +10%.
PE Delta changes from -0.50 to -0.45.
PE magnitude change = -10%.
If these are the respective five-contract averages:
Delta Direction = +10% - (-10%) = +20 percentage points.
Final calculation:
`DeltaDirectionPct = Average(CeDeltaChangePct) - Average(PeDeltaChangePct)`
Vega
For each contract:
`VegaChangePct = 100 × (CurrentVega - PreviousVega) / PreviousVega`
Example:
Average CE Vega change = +10%.
Average PE Vega change = -5%.
Vega Direction = +15 percentage points.
Final calculation:
`VegaDirectionPct = Average(CeVegaChangePct) - Average(PeVegaChangePct)`
Display requirements

* Remove IV Direction display inversion.
* Remove Vega Direction display inversion.
* Use the approved Delta magnitude calculation.
* Do not multiply the calculated percentage by 100 again.
* Clearly label the percentage-change direction.
* Update tooltips and metric documentation.
* Preserve existing raw Greek values and their units wherever used independently.

The result is a difference between two percentage changes, mathematically expressed in percentage points.
Do not change unrelated metrics, including price, strict delta, enriched delta, OI, OFI or activity.
Data quality
Each strike receives equal weight.
Full coverage requires five valid CE and five valid PE contracts.
When fewer contracts are valid, explicitly report partial or insufficient coverage. Any displayed partial result must be clearly distinguished from a full-basket result.
Handle:

* Zero or invalid starting denominators
* Near-zero Delta or Vega values that may produce extreme percentages
* NaN and infinity
* Invalid Greek calculations
* Stale source observations
* Unverified endpoints
* Insufficient window history
* Missing contracts

Do not silently clamp, substitute or invent a threshold for small denominators. Investigate and report any numerical instability and propose a policy if required.
Dependency audit
Before changing shared calculators, identify all consumers of the existing IV, Delta and Vega direction values.
If these values are consumed by strategy logic, model feeds or other services, identify the semantic impact.
The approved change is to the summary metric calculation and presentation. Do not silently change the four paper strategy entry or exit rules.
Add regression tests using unequal starting Greek values to prove that the implementation is the arithmetic average of individual percentage changes, not a ratio of aggregated values.
Include tests for changing ATM, missing contracts, negative PE Delta, display signs and percentage scaling.
6. Comprehensive exception logging audit
We previously implemented exception logging and Telegram exception alerts. I want confirmation that the implementation is comprehensive.
Audit all production exception paths in:

* NiftySignalHost
* NiftySignalObserver
* NiftySignalExecution
* NiftySignalDashboard
* Relevant shared libraries
* Background workers
* Database persistence and query paths
* SignalR publication
* Telegram notification and outbox processing
* Checkpoint creation and recovery
* Strategy evaluation and reconciliation

Inspect all relevant catch blocks, discarded tasks, asynchronous callbacks and failure-return paths.
No unexpected exception should be silently swallowed.
Every unexpected exception must provide sufficient diagnostic context:

* Timestamp
* Service and component
* Operation
* Exception type
* Message
* Stack trace
* Session identifier
* Bar sequence, where applicable
* Strategy identifier, where applicable
* Recovery or retry status

Do not expose passwords, connection strings, broker tokens or other secrets.
Expected cancellation and controlled shutdown are not errors.
Repeated exceptions may be rate-limited, but retain the first occurrence, repeat count, duration and recovery outcome.
Verify fatal startup failures and unexpected background-worker termination are observable.
Verify that all four services actually persist their logs to files, including when running as Windows services.
Do not install handlers that suppress fatal errors or allow invalid application state to continue silently.
Add focused fault-injection tests where existing coverage is insufficient.
7. Trade decision and opportunity logging
This is mandatory.
If a directional strategy condition is satisfied but no paper trade occurs, I must be able to understand the exact reason from the log files.
Review the existing opportunity logging mechanism, including OpportunityLogTests, the persistent opportunity store, ExecutionCoordinator and the strategy runtimes.
Reuse existing reason codes and logging structures wherever possible.
Strategies
Preserve exactly these four enabled paper strategies:

* TOTAL_ACTIVITY_5_10
* TOTAL_ACTIVITY_5_10_AVG5
* TOTAL_VOTE_5_OF_6
* TOTAL_VOTE_5_OF_6_AVG5

Do not alter approved strategy rules.
Decision coverage
For every completed bar and strategy, account for its evaluation outcome:

* Signal satisfied
* No directional signal
* Insufficient inputs
* Unverified frame
* Evaluation skipped
* Entry blocked
* Waiting for Avg5
* Order placed
* Order rejected
* Order filled
* Partial fill
* Expired or cancelled
* Position already open
* Opposite-signal exit
* Reversal eligibility
* Strategy risk or terminal restriction

Where an evaluation cannot happen, record the reason rather than incorrectly reporting that no signal exists.
Entry-block reasons
Include all applicable existing restrictions, particularly:

* Observer unavailable
* Observer processing lag
* Unevaluated completed bars
* Publication or sequence gaps
* Warm-up requirements
* Missing or stale quotes
* Invalid bid/ask
* Excessive spread
* No eligible contract under Rule 8
* Premium outside the approved range
* ATM strike restrictions
* Avg5 unavailable
* Avg5 price condition not satisfied
* Pending exit or reconciliation
* Maximum daily trades
* Daily loss limit
* Capital restrictions
* Entry cutoff
* Existing same-direction position
* Opposite-signal cancellation
* Order expiration without fill

Do not alter the actual safety gates merely to make trades occur.
Required diagnostic values
Include relevant context:

* Session
* Timestamp
* Bar sequence
* Strategy ID and version
* Signal direction
* Evaluated rule conditions and metric values
* Signal satisfaction status
* Entry eligibility
* Decision and reason
* Candidate strike and token
* Quote age
* Bid, ask and mid
* Spread
* Current Avg5 and comparison result
* Observer processing lag
* Existing position state
* Daily trade count
* Relevant risk limits
* Intent, order and position correlation identifiers

Log completed-bar decisions and meaningful subsequent state transitions.
Do not write identical waiting messages on every tick or polling iteration.
Repeated waiting conditions may be summarized with counts and duration, but no meaningful decision or state transition should be lost.
Persistence and reconciliation
Opportunity database records alone are insufficient for my requirement.
Ensure the relevant information is also available in daily log files.
Reuse the committed opportunity lifecycle so that a failed transaction does not appear as a successful committed decision.
If opportunity logging fails, the failure itself must be observable.
Logging failures must not introduce duplicate trades, corrupt the trading ledger or bypass safety protections.
8. Actual Dashboard acceptance testing
I will manually observe the Dashboard during replay.
Verify:

* All four summary grids
* All accumulated bar windows
* IV, Delta and Vega percentage direction
* Depth L5, OFI5 and MicroDev5
* Live quote row
* Option prices and fixed-contract Avg5
* Pending entries
* Open paper trades
* Live bid-based P&L
* Partial profit booking
* Completed trades
* Observer and Execution health
* Entry-block reasons
* Session-close state

Confirm all values update through the actual application pipeline rather than a mocked Dashboard data source.
For selected completed bars, independently calculate the expected IV, Delta, Vega and depth metrics using the recorded inputs and compare them with the displayed values.
Test using real market data, not exclusively synthetic fixtures.
9. Strategy lifecycle acceptance
Verify the existing approved behaviours without modifying them.
In particular:

* Fixed 13,650-unit futures bars
* Approved warm-up and session time restrictions
* Maximum five trades per day per strategy
* Rule 8 premium range and strike selection
* Two-lot default quantity
* Immediate versus Avg5 entry
* Avg5 pending state and revalidation
* DTE/VIX-based partial profit booking
* Opposite-signal exits
* Eligible reversals
* Freshness entry protection
* Risk restrictions
* Terminal liquidation beginning at 15:08
* Exit deadline at 15:10

Do not force trades or manufacture signals to obtain test coverage.
If a particular lifecycle is not naturally exercised by the chosen historical session, report that limitation and cover it with a separate targeted test or suitable historical session.
10. Controlled failure and recovery testing
After establishing a clean baseline replay, perform controlled tests separately.
Test:

1. Stop and restart Observer during a session.
2. Restore the latest valid checkpoint.
3. Recover without a checkpoint where practical.
4. Restart Execution with an existing position or pending intent.
5. Verify no duplicate entries or fills.
6. Pause and resume the recorded tick source.
7. Introduce Observer processing backlog.
8. Verify freshness protection blocks all new entry paths.
9. Verify existing protective exit behaviour remains available.
10. Restart Dashboard and confirm state restoration.
11. Investigate the recurring runtime-not-updated heartbeat warning.
12. Verify orderly session closure.

Measure actual wall-clock recovery durations separately from simulated market-time progression.
Preserve baseline and failure-test evidence separately so deliberate failures do not contaminate normal-session results.
11. Daily log analysis capability
Going forward, we will analyse the log files after every market session.
Establish a consistent, easily retrievable daily diagnostic bundle containing:

* Host logs
* Observer logs
* Execution logs
* Dashboard logs
* Session and bar publication summary
* Opportunity decisions and outcomes
* Paper order and fill summary
* Strategy results
* Missing-metric diagnostics
* Exception summary
* Recovery and processing-lag summary

Prefer the existing log formats and a small read-only PowerShell collection/reporting script. Do not introduce a separate observability platform.
The session report should include:
System reliability

* Ticks received and persisted
* Completed and published bars
* Publication gaps and retries
* Observer heartbeat interruptions
* Processing lag statistics
* Freshness-block frequency and duration
* Recovery count and duration
* Unexpected exceptions
* Checkpoint failures
* Unresolved orders or positions

Metric coverage

* Unavailable Depth L5 cells by grid and window
* Exclusion reasons
* OFI5 and MicroDev5 coverage
* IV, Delta and Vega endpoint coverage
* Unexpected calculation discrepancies

Strategy opportunity analysis
For each of the four strategies:

* Evaluated bars
* Directional signals
* Blocked signals by reason
* Avg5 pending entries
* Orders placed
* Orders rejected
* Orders expired
* Filled trades
* Partial exits
* Completed trades
* Gross and net P&L
* MAE and MFE where supported
* Holding duration
* Percentage of the session in a position

Reconcile decisions with persisted opportunity records, orders, fills and positions.
Avoid double-counting repeated waiting states as independent trading opportunities.
Identify any discrepancy explicitly.
12. Implementation and testing order
Proceed in the following order:
Phase A — Audit

* Inspect replay feasibility.
* Inspect metric calculation and dependency paths.
* Identify logging coverage gaps.
* Inspect existing depth exclusion diagnostics.
* Identify required files and the scope of changes.

Phase B — Approved corrections

* Implement the IV, Delta and Vega calculation changes.
* Correct confirmed depth defects and improve unavailable-value diagnostics.
* Close exception logging gaps.
* Close trade decision logging gaps.
* Add focused regression tests.

Phase C — Replay

* Establish isolated replay infrastructure.
* Run all four services locally.
* Validate a short recorded segment.
* Provide exact commands for me to operate the replay.
* Run the complete historical session.
* Allow me to observe the actual Dashboard.

Phase D — Reliability acceptance

* Perform controlled restart and recovery tests.
* Analyse logs.
* Reconcile strategy decisions and ledger state.
* Fix only confirmed correctness or operational defects.

Phase E — Release readiness

* Run affected regression tests and the final full regression suite.
* Review source changes and dependencies.
* Determine which earlier certification evidence remains applicable.
* Repeat affected certification checks where necessary.
* Build and validate final release packages.
* Provide a final readiness assessment.

13. Mandatory acceptance criteria
The release is not considered ready unless:

* The actual Dashboard is observable during replay.
* Replay data remains causal and isolated.
* All four approved paper strategies are loaded.
* Greek percentage aggregation matches the approved formulas.
* Every unavailable Depth L5 cell has an explainable cause.
* No valid available depth evidence is accidentally discarded due to an implementation defect.
* No unexpected exception is silently swallowed.
* Every satisfied directional signal has an explainable decision or outcome.
* Paper decisions and fills reconcile with the ledger.
* Recovery does not generate duplicate trades.
* Freshness protection remains effective.
* All remaining positions and order states are accounted for at session close.
* Existing deployment safety protections remain intact.

Do not treat a lack of trades or poor profitability as an operational failure if the system correctly follows its configured rules.
14. Final deliverables
Provide:

1. Replay feasibility and architecture assessment.
2. Exact changes made and why.
3. Files changed.
4. Ready-to-run local replay commands.
5. Dashboard URL and observation instructions.
6. Metric correctness evidence.
7. Exception-path audit findings.
8. Trade decision logging coverage evidence.
9. Full-session replay results.
10. Recovery test results.
11. Daily log bundle and analysis report.
12. Regression test results.
13. Remaining limitations and blockers.
14. Certification impact.
15. Final GO/NO-GO recommendation for Monday paper trading.

Keep implementation narrow and rigorous.
Do not expand into strategy optimization, machine learning, new trading rules or unrelated architectural improvements.
Do not commit, merge, push or deploy until I review and approve the final results.
Real-money trading remains NO-GO.
