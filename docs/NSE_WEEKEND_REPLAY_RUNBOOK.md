# Reduced-scope market replay: run book

**Status (2026-11-28): built, compiled and unit-tested; not yet run.** No replay result exists, and the Dashboard has not yet been started in replay mode.

## What runs

| Part | In the replay |
|---|---|
| Recorded ticks | Copied unchanged (original ids, timestamps, instruments, five depth levels) into `replay_trading`; the feeder reveals them in id order, 250 ms after each recorded receive time |
| Observer | Production registration, configuration file and live / recovery code, driven by a copy of the service loop; Top-5 futures and options switched on |
| Execution | The production service worker, configuration file and the four strategy files |
| Dashboard | The production executable against the replay databases, in replay mode (below) |
| Live quotes | Each newly visible tick is sent to the Dashboard's push hub with the production client, as the Host would |
| Clock | Observer and Execution get a clock running at 1x from the recorded day; the tool publishes it in `replay_trading.replay_clock` for the Dashboard. The machine clock is not changed |

## Not covered

- Host: broker session, websocket decoding, instrument resolution, tick persistence. **This is not broker ingestion certification.**
- The Observer service's own loop, market-window gate and ownership lock; Windows service hosting; Telegram (a local file stub).
- Speeds above 1x (freshness limits would be distorted).
- A few Observer metadata stamps use the system clock (recovery heartbeat and recovery times). While a recovery runs, the Observer heartbeat therefore looks fresh to Execution and to the Dashboard banner; the status is still not `Live`, and the banner cannot report "recovery too long".

## Dashboard replay mode

Enabled only by `Replay:Enabled=true` (the run script sets it). Off by default; when off, nothing is registered and every page reads the system clock as before. When on, the Dashboard refuses to start unless both databases are loopback, not on port 5432, named `replay_trading` / `replay_ledger`, the Telegram token is empty, and Telegram alerts and screenshots are off. Broker requests are blocked.

| On the home page | In replay mode |
|---|---|
| Banner | Fixed "REPLAY MODE" bar with the simulated date and time |
| Header, connection, quote ages, incomplete bar | Simulated time |
| Summary grids and other observer panels | The replayed day, refreshed as bars complete, as live |
| Session selector | "Replay day (live)" or a session of an earlier day, as stored by `prepare`. Only the observer panels follow it; the quote bar and paper tables stay on the replay day. What earlier sessions contain has not been checked |
| Paper trading tables | Pending Avg5 entries, open positions, unrealized and partial results, closed positions, execution status, from the replay ledger |
| FlatTrade login panel | Hidden |

Limits:

- Only the home page and the pinned view follow the replay. `/legacy`, `/paper-live`, `/live-options-score`, the screenshot status page and the NPT1 trade pop-ups are not covered (the paper-live trading schema is not registered).
- Causality rests on the data: the `ticks` table holds only ticks already revealed. The whole day sits in `ticks_all` in the same database, which the Dashboard never reads. The day's instrument list is complete from the start, as it is live.
- After starting a new run, reload the browser page.
- The "New entries" switch works and writes to the scratch database only.

## Commands (Windows PowerShell, repository root)

```powershell
cd D:\Projects\NSE-release-20261124
```

```powershell
.\scripts\replay\Run-MarketReplay.ps1 -Action build
```

```powershell
.\scripts\replay\Run-MarketReplay.ps1 -Action prepare
```

Wait for `PREPARED` before continuing: `prepare` creates every database the Dashboard reads, and the `dashboard` action refuses to start without them. Stop a running Dashboard before `build` (it locks its files).

Second window:

```powershell
.\scripts\replay\Run-MarketReplay.ps1 -Action dashboard
```

First window:

```powershell
.\scripts\replay\Run-MarketReplay.ps1 -Action run
```

A late start for a quick look (the Observer recovers everything before it, as after a restart):

```powershell
.\scripts\replay\Run-MarketReplay.ps1 -Action run -Start 10:00:00
```

Resume after an abrupt stop (closed window), 2 simulated minutes of downtime from where it stopped:

```powershell
.\scripts\replay\Run-MarketReplay.ps1 -Action run -Resume -Start 11:02:00
```

Dashboard: `http://localhost:5210` (user `admin`, the password you choose when starting it). Until `run` has loaded its starting ticks the banner says there is no simulated time. The run also prints `PINNED VIEW: http://localhost:5210/adaptive-screenshot/<id>` after the first completed bar.

Logs: `D:\perf-scratch\out\replay\<day>-<run time>\logs`. Local Telegram messages: `telegram-stub.txt` beside them.

## Greek check and depth coverage (after, or during, a run)

```powershell
.\scripts\replay\Run-MarketReplay.ps1 -Action analyze
```

Read-only on the replay observer database. Compares the IV / Delta / Vega changes the Dashboard serves (every completed bar, three Total grids, five windows) with a second calculation over the stored per-strike rows, writes a worked example, and counts the causes of missing Depth L5. Report: `D:\perf-scratch\out\replay\analysis-<day>-<time>.md`. It ends with an error if any Greek cell differs.

## Diagnostics after a run

```powershell
.\scripts\collect-daily-diagnostics.ps1 -TradeDate 2026-11-23 -LogDate (Get-Date) -LogRoot D:\perf-scratch\out\replay -OutputRoot D:\perf-scratch\out\diagnostics -Psql "C:\Program Files\PostgreSQL\18\bin\psql.exe" -PgPort 54340 -PgUser postgres -TickDatabase replay_trading -ObserverDatabase niftysignal_adaptive_observer -ExecutionDatabase replay_ledger
```

With more than one run on the same date, point `-LogRoot` at one run's folder.

## Database integration tests (not during a replay)

```powershell
.\scripts\replay\Run-DatabaseTests.ps1
```

With the recorded-data Host replay test as well:

```powershell
.\scripts\replay\Run-DatabaseTests.ps1 -ReplaySource "Host=localhost;Port=5432;Database=niftysignal_vm_copy;Username=research_ro"
```

## Safety

The tool refuses a target cluster that is not loopback, is on port 5432 or shares the source's port. It drops only `replay_trading`, `replay_ledger`, `replay_observer_priors` and `niftysignal_adaptive_observer` **on the scratch cluster**, and only databases it marked itself. The source connection is forced read-only.
