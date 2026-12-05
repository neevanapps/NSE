# Level-5 source and persistence audit (written 1 December 2026, code review only)

Database contents were verified afterwards from the 1 December export: see `report.md` (stored rows present for both sessions and reproduced exactly from raw ticks).

## Deployed builds (from service startup logs)

| Date | Host | Observer | Execution |
|---|---|---|---|
| 30 Nov | b2cfa740 | b2cfa740 | b2cfa740 |
| 1 Dec | 491812b | 491812b | f7a6956 |

Code reviewed at b2cfa740 (`D:\NiftySignal\source`). `git diff b2cfa740 491812b` changes no file in `NiftySignal.AdaptiveObserver`, `AdaptiveObserverData` or `MarketSummary`;
the changes in `ObserverRuntime` and `Host/MarketDataIngestionWorker.cs` are timing diagnostics, an observation-cache budget and progress reporting. The depth calculation and storage are the same on both days.
Dashboard build identity was not found in its logs.

**Enablement:** the shipped `appsettings.json` has `Adaptive:Top5Microstructure` `Enabled=false`, `OptionsEnabled=false`. The installer (`deployment/install/InstallLib.ps1`) writes both as `true`,
with the observer as a separate process, into `appsettings.Local.json`. Those local files are access-protected and were not read. Stored rows are the proof of enablement.

## Lifecycle

| Stage | Where | Behaviour |
|---|---|---|
| Reception | `Ingestion/FlatTrade/FlatTradeFeedState.cs` | Partial feed messages are merged per token. A tick row is the merged state after a message, not a separate exchange snapshot. Depth is stored only when all ten prices have been seen; **a quantity never received is stored as 0** |
| Raw storage | `Host/MarketDataIngestionWorker.cs`; database `niftysignal`, table `ticks` | `bid1..5_price/qty`, `ask1..5_price/qty`, `Id`, `Token`, `ExchangeTimestamp`, `ReceivedAt`. No deletion of ticks was found in non-test code (the "capped retention" comment has no implementation found) |
| Depth events | `AdaptiveObserver/Depth5Channel.cs` (`AdaptiveDepthNormalizer`) | New snapshot when levels 2-5 change. If only level 1 changes, the held book is marked superseded (unavailable). No depth gives a no-depth event. Availability time = later of exchange and received time |
| Calculation | `Depth5Metrics.cs`, `FuturesDepth5.cs`, `OptionsDepth5.cs` | Per token. Freshness limit 5 s between OFI endpoints. The same tracker for futures and every contract of the frozen option universe |
| Bar accumulation | `FuturesDepth5Tracker.Complete` | Bar is (start, end] of each Fixed13650 futures bar |
| Persistence | `ObserverRuntime/AdaptiveSupplementalPersistence.cs`; database `niftysignal_adaptive_observer` | Insert if missing, verify if present, never overwrite. A mismatch writes a per-bar marker in `adaptive_projection_health` |
| Dashboard | `Dashboard/Services/AdaptiveObserverDataService.cs`, `Depth5Projection.cs`, `MarketSummary/DepthSummary.cs` | Reads v2 rows only; option rows only when attested and unchanged |

`Depth5EventKind.FeedGap` exists but nothing in the code reviewed produces it: a reconnect is only visible through staleness or missing rows.

## Metric definitions (version `futures-depth5-v2` / `options-depth5-v2`, event-based)

| Metric | Per bar, stored | Value over a window |
|---|---|---|
| OFI5 | `Ofi5` (net), `GrossOfi5`, `Ofi5Transitions` (direct and bridged counts, baseline resets) | sum of net / sum of gross. Price-aligned five-level order-flow imbalance between consecutive valid books |
| MicroDev5 | `MicroDev5EventSum`, `Tob5EventSum`, `ValidMicroDev5Events` | sum / events; event value = half spread x (bid qty - ask qty) / total qty over five levels |
| Depth L5 | `BidNotionalEventSum`, `AskNotionalEventSum`, `ValidDepthEvents` | (bid - ask) / (bid + ask) of pooled event notionals |

Each distinct valid book counts once; no time weighting. A bar without an eligible event has **null sums and count 0** (unavailable); a genuine zero imbalance has a non-null value with count above 0.
Older `*-depth5-v1` rows are time-weighted, use the `*TimeWeighted` columns and are not served.

Total-options values (`DepthSummaryCalculator.Direction`): basket resolved around the bar's close ATM; a contract counts for Depth L5 / MicroDev5 only with eligible events in every bar of the window
(verified zero-duration bars excepted), for OFI5 with a row in every bar; CE and PE pooled separately; direction = CE - PE (MicroDev5 raw), OFI5 = (CE net - PE net) / (CE gross + PE gross).

## Tables

| Table | Key | Content |
|---|---|---|
| `adaptive_futures_depth5_bars` | `SessionId, BarSeq, MetricsVersion` | one row per bar: sums, counts, coverage counters (`SnapshotEvents`, `SupersededMarkers`, `InvalidSnapshots`, `RepeatSnapshotsIgnored`, `NoDepthEvents`, `FeedGapEvents`) |
| `adaptive_options_depth5_bars` | `SessionId, BarSeq, Token, MetricsVersion` | same, plus symbol, expiry, strike, side, for every universe contract |
| `adaptive_options_depth5_attestation` | `SessionId, BarSeq, MetricsVersion` | per-token row digests |
| `adaptive_projection_health` | | known-invalid bars |
| `adaptive_bar_close_atm`, `adaptive_future_bars`, `adaptive_sessions` | | ATM at close, bar boundaries, option universe |

The `Depth5*Seconds` columns belong to v1 time accounting and are not part of v2 values.

## Rolling windows

Production displays **5, 10, 50, 100 bars and Day** (`MarketSummary/Metric.cs`, `SummaryWindow.All`). It has **no 3-bar summary**; 1-bar values are the per-bar rows.
Any window, including 1 and 3, can be computed from the stored sums with the same pooling rule; a 3-bar value would be a research value, not a production display.

A 5-bar window of OFI5 is "OFI5 over 5 bars". It is unrelated to the Level-1 "OFI over 5 bars" used in Phases 3 and 4.
