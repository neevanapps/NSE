# Integration and readiness: desktop paper session, 30 November 2026

Prepared 28 November. Companions: [runbook and checklist](NSE_DESKTOP_DEPLOYMENT_20261130.md),
[database](NSE_DESKTOP_DATABASE_20261130.md), [proxy](FLATTRADE_PROXY.md).

## 1. Accepted checkpoint

| Check | Result |
|---|---|
| Release build, TrueIP worktree | 0 errors, 12 warnings |
| Full Release test suite | 3,192 passed, 0 failed, 170 skipped (3,362) |
| Skipped | PostgreSQL and replay-source tests: no `NSE_*` variable set. **Not run** |
| Merged tree | **never built or tested** |

Functional changes are frozen. No code changed after the checkpoint; this round added documents and SQL files only.

## 2. TrueIP changed-file inventory

Worktree `D:\Projects\NSE-trueip-20261128`, branch `feature/flattrade-trueip-static-ip`, base
`b8f5f70c9d55ce80e31fab185f00660b90f6171f`. All uncommitted.

Modified (added/removed lines):

| File | +/- |
|---|---|
| `Directory.Packages.props` | 1/0 |
| `NiftySignal.Dashboard/Components/Pages/Home.razor` | 1/0 |
| `NiftySignal.Dashboard/Hubs/MarketDataHub.cs` | 5/0 |
| `NiftySignal.Dashboard/Program.cs` | 4/1 |
| `NiftySignal.Host/MarketDataIngestionWorker.cs` | 52/8 |
| `NiftySignal.Host/Program.cs` | 4/1 |
| `NiftySignal.Ingestion/FlatTrade/FlatTradeAuthClient.cs` | 55/23 |
| `NiftySignal.Ingestion/FlatTrade/FlatTradeFeedState.cs` | 2/1 |
| `NiftySignal.Ingestion/FlatTrade/FlatTradeOptions.cs` | 3/0 |
| `NiftySignal.Ingestion/FlatTrade/FlatTradeTickSource.cs` | 30/4 |
| `NiftySignal.Ingestion/NiftySignal.Ingestion.csproj` | 2/0 |
| `NiftySignal.ObserverRuntime/DashboardPushClient.cs` | 18/0 |
| `docs/REVIEW_FINDINGS.md` | 4/0 |
| `spikes/FlatTradeSpike/FlatTradeFeedClient.cs` | 4/3 |
| `spikes/FlatTradeSpike/FlatTradeRestClient.cs` | 4/3 |
| `spikes/FlatTradeSpike/FlatTradeSpike.csproj` | 4/0 |
| `spikes/FlatTradeSpike/Program.cs` | 21/2 |
| `spikes/FlatTradeSpike/SpikeConfig.cs` | 2/1 |

New (untracked; include all in the commit):

- `NiftySignal.Dashboard/Components/Dashboard/FlatTradeConnectivityPanel.razor`
- `NiftySignal.Dashboard/Services/FlatTradeConnectivityStore.cs`
- `NiftySignal.Domain/FlatTradeConnectivitySnapshot.cs`
- `NiftySignal.Host/FlatTradeConnectivityHostSink.cs`
- `NiftySignal.Ingestion/FlatTrade/FlatTradeFailures.cs`
- `NiftySignal.Ingestion/FlatTrade/Connectivity/`: `FlatTradeConnectivity.cs`, `FlatTradeConnectivityMonitor.cs`, `FlatTradeConnectivityRegistration.cs`, `FlatTradeProxyOptions.cs`
- `NiftySignal.Tests/Ingestion/`: `FlatTradeEgressVerificationTests.cs`, `FlatTradeHttpsProxySupportTests.cs`, `FlatTradeProxyFakes.cs`, `FlatTradeProxyTests.cs`
- `docs/FLATTRADE_PROXY.md`, `docs/NSE_DESKTOP_DEPLOYMENT_20261130.md`, `docs/NSE_DESKTOP_DATABASE_20261130.md`, `docs/NSE_DESKTOP_READINESS_20261130.md`
- `docs/examples/flattrade-proxy.host.appsettings.example.json`, `docs/examples/flattrade-proxy.dashboard.appsettings.example.json`
- `docs/desktop-db/`: `history-days.md`, `create-databases.sql`, `export-history.sql`, `import-history.sql`, `verify-history.sql`, `grants-tick.sql`, `grants-volume.sql`, `grants-observer.sql`, `grants-ledger.sql`

## 3. Integration instructions

Release handover, 28 Nov 13:17 (from the release session): `D:\Projects\NSE-release-20261124`, branch
`feature/weekend-replay-acceptance`, base `b8f5f70`, **not final** (56 tracked changes, 30 new files; test runs and
owner-run replay checks pending; it will report when done). Rechecked here by file name: the overlap with TrueIP is
still exactly the three files below. Nothing in that worktree was changed by this session.

| Release session states | Consequence |
|---|---|
| No migration, database or schema change; `OptionsDepth5Attestation.cs` adds an optional read output | database plan unchanged; still run the model check after merge |
| `CompiledStrategy`, `Consumer`, `StrategyRuntime`, `DbFrameInputSource` changes are logging or observation only | not reviewed here |
| Dashboard and MarketSummary changes are functional: Greek Day baseline, zero-duration coverage, lifecycle fix, residual grid removal, replay mode | release tests cover them |
| Deployment must include a `Serilog` section in Dashboard `appsettings.json` and four Serilog package references in its csproj (`logs/niftysignal-dashboard-.log`), and a Host startup log file | check in the published output |
| Screenshot capture now expects four grids | runbook check |
| `scripts/replay/Run-DatabaseTests.ps1` is owner-run and fixed to port 54340; PostgreSQL tests not run on that tree | the 54341 commands below set their own variables |
| Replay mode is off unless `Replay__Enabled=true` | leave unset |

Later message from the release session (28 Nov): it is still running Release builds and tests there for about 1 to 1.5
hours, with no database access. **Unpreserved replay evidence is in the scratch cluster (54340, `D:\perf-scratch\pg`):**
databases `replay_ledger`, `niftysignal_adaptive_observer`, `replay_trading` and `replay_observer_priors`. Do not drop,
recreate or truncate them; it also asks that the cluster not be stopped. Before Monday's session, have that session
confirm the evidence is preserved and that a running cluster can be stopped.

Order (each commit and merge needs your approval):

1. The release owner declares the work final, runs its tests and commits in the release worktree.
2. Commit in the TrueIP worktree. No secrets: the only settings files added are the sanitized examples.
3. Merge in a new worktree:

```powershell
git -C D:\Projects\NSE-release-20261124 worktree add D:\NiftySignal\source -b release/desktop-20261130 feature/weekend-replay-acceptance
```
```powershell
git -C D:\NiftySignal\source merge --no-ff feature/flattrade-trueip-static-ip
```

Three files are changed by both branches. Keep both sides; never take a whole file. Resolve them even if Git merges
them without conflict markers, and check the result against the following.

`NiftySignal.Dashboard/Components/Pages/Home.razor`: keep every release change including `<ReplayBanner />`; one line
is added after the health banner:

```razor
    <ExecutionHealthBanner />
    <FlatTradeConnectivityPanel />
```

`NiftySignal.Dashboard/Program.cs`: keep `var replay = ReplayMode.Register(...)`; add
`using NiftySignal.Ingestion.FlatTrade.Connectivity;`; replace the release's two lines
(`var flatTradeClient = ...AddHttpClient<FlatTradeAuthClient>();` and the `if (replay) flatTradeClient...` line) with,
**in this order**:

```csharp
builder.Services.AddFlatTradeBrokerClient();
if (replay) builder.Services.AddHttpClient<FlatTradeAuthClient>().ConfigurePrimaryHttpMessageHandler(() => new ReplayBlockedHandler());
builder.Services.AddSingleton<FlatTradeConnectivityStore>();
```

The replay handler must be configured after the broker client so that it wins. Independently, the shared transport
refuses broker and proxy traffic when `Replay:Enabled=true`.

`NiftySignal.Host/Program.cs`: add the same using; replace `AddHttpClient<FlatTradeAuthClient>();` with:

```csharp
    builder.Services.AddFlatTradeBrokerClient();
    builder.Services.AddSingleton<IFlatTradeConnectivitySink, FlatTradeConnectivityHostSink>();
```

The instrument-master `AddHttpClient` lines stay (direct downloads).

4. Verify on the merged tree:

```powershell
Set-Location D:\NiftySignal\source; dotnet build NiftySignal.slnx -c Release --nologo
```
```powershell
dotnet test NiftySignal.Tests\NiftySignal.Tests.csproj -c Release --no-build --nologo
```

Also check that no model change lacks a migration (the release edits `OptionsDepth5Attestation.cs`):

```powershell
dotnet tool restore; $env:ConnectionStrings__NiftySignalDb='Host=127.0.0.1;Port=1;Database=niftysignal'; foreach($p in 'NiftySignal.Persistence','NiftySignal.VolumeBarData','NiftySignal.AdaptiveObserverData','NiftySignal.PaperEngineV2.Data'){ Push-Location $p; dotnet ef migrations has-pending-model-changes --configuration Release; Pop-Location }; Remove-Item Env:\ConnectionStrings__NiftySignalDb
```

(Not run. Only migration script generation was run here, for the first three projects.)

### PostgreSQL suite, once, on the merged tree

Use a throwaway cluster of its own (creating it is your step), not research, not the replay scratch cluster, and
**never 5433**: `NSE_DASHBOARD_SEED_CONN` only refuses port 5432, so it would accept the production instance and
write synthetic data into `niftysignal` there.

```powershell
& "C:\Program Files\PostgreSQL\18\bin\initdb.exe" -D D:\NiftySignal\diagnostics\pgtest -U postgres -A trust -E UTF8
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\pg_ctl.exe" -D D:\NiftySignal\diagnostics\pgtest -o '-h 127.0.0.1 -p 54341' -l D:\NiftySignal\diagnostics\pgtest.log start
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\createdb.exe" -h 127.0.0.1 -p 54341 -U postgres niftysignal_trading_test
```
```powershell
$env:NSE_TRADING_TEST_DB='Host=127.0.0.1;Port=54341;Database=niftysignal_trading_test;Username=postgres'; $env:NSE_ADAPTIVE_MIGRATION_TEST_DB='Host=127.0.0.1;Port=54341;Database=postgres;Username=postgres'; dotnet test NiftySignal.Tests\NiftySignal.Tests.csproj -c Release --no-build --nologo; Remove-Item Env:\NSE_TRADING_TEST_DB,Env:\NSE_ADAPTIVE_MIGRATION_TEST_DB
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\pg_ctl.exe" -D D:\NiftySignal\diagnostics\pgtest stop
```

Tests needing recorded data (`NSE_V2_REPLAY_SOURCE`, `NSE_V2_DASHBOARD_DB`) and `NSE_MEMORY_BENCH` stay skipped unless
you point them at read-only copies; record the final skip count and reasons.

### The combined release must retain (verify after merge)

| Item | Present in | How to confirm |
|---|---|---|
| Independent Observer and Execution services | base | separate projects; `Process=Separate` |
| Exactly four paper strategies, fifth disabled | base and release strategy files | execution log at start |
| Fixed 13,650 futures-volume clock | base (`AdaptiveFixedClockV1`) | default clock mode; tests |
| Greek and Day-baseline corrections (`GreekChange.cs`) | release, uncommitted | release tests |
| Zero-duration bar coverage (`ZeroDurationBars.cs`) | release, uncommitted | release tests |
| Dashboard lifecycle fix | release, uncommitted | `ComponentLifetimeTests` |
| Residual grid removal (approved residual-grid changes) | release, uncommitted (not reviewed here) | Dashboard and four-grid capture |
| Dashboard and Host file logging | release, uncommitted | log files appear at the rehearsal |
| Decision and exception logging (`DecisionLog`, `FailureEpisode`) | release, uncommitted | `ExecutionLoggingTests` |
| Recovery, freshness and execution safeguards | base; release edits Execution files | full suite |
| TrueIP enforcement, no direct fallback | TrueIP | `FlatTrade*` tests, `ReplayModeTests` |

No strategy rule and no depth-aware execution is introduced by this workstream.

## 4. Blockers

Must be closed before a Monday paper session:

| # | Blocker | Owner action |
|---|---|---|
| B1 | Release work not final, nothing committed or merged; merged tree never built | release owner, then section 3 |
| B2 | PostgreSQL suite not run | section 3 |
| B3 | Production instance 5433 not provisioned | database document section 5 |
| B4 | History subset not copied; without the 13 discovery sessions the Observer cannot start; the copy comes from a source ending 23 Nov and its acceptance by the Observer is untested | database sections 1.4, 1.5, 5; rehearsal |
| B5 | Services not installed or repointed; September binaries unusable | runbook sections 3-5 |
| B6 | Local settings and proxy password not provisioned | runbook section 6 |
| B7 | Flattrade through TrueIP (registered IP, login, REST, WebSocket) never tested | separate authorization; WebSocket only in market hours |

Accepted risks or open checks (decide, do not assume):

| # | Item |
|---|---|
| R1 | Four services plus PostgreSQL never load tested together; Observer full-day recovery with Top-5 never measured |
| R2 | Failure flags unverified; Host fatal exit probably not restarted |
| R3 | 24-27 November absent: Strong/Weak threshold and IV-rank history may differ from the VM's |
| R4 | Role grants, schema scripts, history scripts, runbook commands: none executed against a database or service (only schema script generation ran) |
| R5 | Proxy credentials unencrypted to TrueIP (F82); passwords plaintext at rest |
| R6 | `ifconfig.co` outage over 15 minutes blocks new broker calls and reconnects |
| R7 | VM must stay off: a second login would compete for the broker session |
| R8 | Disk topology unverified; backups may share the disk with the data |
| R9 | Telegram delivery from the desktop unverified |

## 5. Assessment

**NOT READY today (Saturday).** A Monday paper session is possible only if B1-B6 are closed and rehearsed on Sunday;
B7 is first proven on Monday morning for the WebSocket. Suggested order: Saturday B1 and B2; Saturday or Sunday B3
and B4; Sunday B5, B6 and the rehearsal; B7 login test when authorized.

**No-go on Monday** if any of: merged build or tests failing; history verification different; egress not verified;
registered IP differs; Observer reports missing discovery sessions; execution shows other than four enabled
strategies; free space under 20 GB. No session is the safe outcome. **Real money: NO-GO.**

## 6. What was not inspected or done

No database, VM, broker, TrueIP or Telegram contact from this session. No service, power, configuration or credential
change. No commit, merge, push or deployment. Earlier refused commands were not retried: Windows service, recovery,
memory and power queries (owner commands are in the runbook), a settings-file helper test, release-directory diffs,
and one search that included settings files (no `appsettings.Local.json` was read; committed `appsettings.json` files
of the TrueIP worktree were read on 28 Nov while preparing this inventory). The two default `postgresql.conf` files
were read for non-comment settings.
