# Desktop production database: inventory, configuration, capacity, migration

**Prepared, not executed.** No cluster, database or service was created or changed. Paper only; real money NO-GO.
Sources: code of the TrueIP worktree (base `b8f5f70`; the uncommitted release changes also edit
`NiftySignal.Observer/Program.cs`, `NiftySignal.ExecutionService` and `OptionsDepth5Attestation.cs`, so re-verify on
the merged tree) and, where marked, owner reports or repository documents. No database was queried.

## 1. Inventory

### 1.1 Databases of the production instance (5433)

| Database | Name set by | Migrates / owns schema | Writes | Reads |
|---|---|---|---|---|
| tick: `niftysignal` | `ConnectionStrings:NiftySignalDb` | Host at start (`Host/Program.cs:232`) | Host; Dashboard (`flattrade_session`, `instruments`, `kill_switch_state`) | Observer and Execution (`instruments`, `ticks`), Dashboard |
| `niftysignal_volume_bars` | **fixed in code** | Host at start (`:237`) | Host | Dashboard |
| `niftysignal_adaptive_observer` | **fixed in code** | Observer at start (`Observer/Program.cs:38`); Host only if `InHost` | Observer; Dashboard (`adaptive_screenshot_jobs`) | Execution, Dashboard |
| ledger: `niftysignal_trading` (chosen name) | `ConnectionStrings:TradingPaperLive` | **owner-run** `pev2-schema.idempotent.sql` | Execution (schema `pev2`) | Dashboard (read-only session) |

Not needed: schemas `trading` and `npt1m1` (paper-live and NPT1 stay disabled; their Dashboard pages have no data,
rendering without them is not verified). `niftysignal_vm_copy`, `niftysignal_backtest_analysis` and the `*_livetest*`
names are hardcoded only in research CLI tools (`NiftySignal.VolumeBarData`), not in the four services.
Never name the ledger `niftysignal_trading_test`: the tests drop schema `trading` there.

### 1.2 Connection strings

| Item | Behaviour |
|---|---|
| Derived databases | `NpgsqlConnectionStringBuilder(base) { Database = ... }`: only the database changes, so **host, port, user, password and options propagate**. Sites: `Host/Program.cs:63-69`; `AdaptiveObserverRegistration.cs:30-32`; `Dashboard/Program.cs:100-121`; `ExecutionWorker.cs:63`; design-time factories |
| Consequence | one login per service for every database it derives |
| Execution | adds `Timeout=5`, `CommandTimeout=10` (`ExecutionWorker.cs:104-109`) |
| Dashboard ledger | adds `default_transaction_read_only=on`; V2 view also `statement_timeout=5000`, pool 4 |
| Pools | otherwise Npgsql default (100 per distinct string per process); advisory-lock connections are dedicated |
| Override order | `appsettings.json`, environment, command line, then **`appsettings.Local.json` last (wins)** in all four services. An environment variable cannot override a key present in the local file; a missing local key falls back to the shipped value. Set both connection strings explicitly |

### 1.3 Migrations, extensions, version

Execution and Dashboard migrate nothing. Host and Observer call `Database.Migrate()` before running; apply the same
scripts beforehand (section 5) so the first start has nothing to do. Observer migrations of this release:
`20261124060445`, `20261124064802`, `20261125074852`, `20261126043514`, `20261126053253`, `20261126080333` (all in a
fresh database). Ledger: up to `20261126053557_AddExecutionService`, version 2, `pev2-journal/1`.
No extension is required (generated tick, volume and observer scripts contain no `CREATE EXTENSION`; none found in
service code). PostgreSQL 18, already installed; both local clusters are version 18. **The PostgreSQL test suite has
not been run on this tree.**

### 1.4 Data dependencies: what must exist on Monday

| Data | Needed by | If empty | Action |
|---|---|---|---|
| NIFTY future ticks and instruments of **13 fixed sessions, 8-25 Sep** (or their `adaptive-v1` rows in the observer database) | `AdaptiveHistoricalBootstrapService.EnsurePriorSessionsAsync`, called before every first live start | **Observer throws "required frozen discovery sessions missing" and never goes live** | copy (mandatory) |
| Same for the latest 30 trading days | fixed 13,650 clock Strong threshold (needs at least 10 complete sessions) | no Strong/Weak calibration | copy |
| `score_snapshots` of the latest 20 sessions | Host IV-rank seed (`MarketDataIngestionWorker.cs:925`) | silently same-day-only below 5 sessions | copy |
| Today's instruments | all | resolved by the Host from the broker | none |
| Today's snapshots, volume bars, gaps | restart warm-up | normal | start empty |
| `flattrade_session`, `kill_switch_state` | login, kill switch | seeded by migration | **never copy** the token |
| `paper_trades`, `strike_snapshots`, core snapshots, older ticks | history display only | past days not visible in this instance | leave in source |
| Observer checkpoints, bars, publications | same-session recovery | normal for a new day | start empty |
| Ledger (positions, journal) | same-day state; no prior-day dependency found | normal; VM paper history stays on the VM | start empty |

The in-Host legacy trading engines are not called or not hosted in this build (`MarketDataIngestionWorker.cs:508-518`,
`Host/Program.cs:163-179`); the four paper strategies run only in Execution.

### 1.5 Authoritative source

| Candidate | State | Use |
|---|---|---|
| VM PostgreSQL | production writer; powered off (repository doc of 26 Nov) | most recent; not accessed. Taking a dump means starting the VM: your decision, and its Host service must first be unable to start |
| `niftysignal_vm_copy` on desktop 5432 | owner-reported 23 Nov: 87 GB, about 290.6 M ticks, 4 Sep-23 Nov | **recommended source** (read-only) |
| VM dump files on the desktop | unknown; `sync-vm-database.ps1` deletes its dump unless `-KeepDumpFile` | check |
| desktop `niftysignal` / observer database on 5432 | September deployment; content unknown | check; do not assume production |

Known gaps with the copy: **24-27 November is missing** (threshold window and IV history end earlier than on the VM),
and the incremental sync tops up only `ticks` and `instruments`, so `score_snapshots` may end earlier still (checked
below). A rebuilt observer history need not give the VM's thresholds, because the threshold uses whichever prior
sessions exist. If an authoritative observer database exists (VM dump), restoring it instead preserves them; then
unfinished sessions in it may log recovery errors outside market hours because their ticks were not copied.

Checks (read-only; psql prompts for the password):

```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h localhost -p 5432 -U postgres -d postgres -c "SELECT datname, pg_size_pretty(pg_database_size(datname)) FROM pg_database WHERE NOT datistemplate ORDER BY 1" -c "SHOW data_directory" -c "SHOW shared_buffers"
```
```powershell
$env:PGOPTIONS='-c default_transaction_read_only=on'; 'SELECT min("AsOfDate"), max("AsOfDate"), count(DISTINCT "AsOfDate") FROM instruments; SELECT min("ReceivedAt"), max("ReceivedAt") FROM ticks; SELECT min("ComputedAt"), max("ComputedAt") FROM score_snapshots; SELECT count(*) AS migrations, max("MigrationId") FROM "__EFMigrationsHistory";' | & "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h localhost -p 5432 -U postgres -d niftysignal_vm_copy; Remove-Item Env:\PGOPTIONS
```

Does any existing observer database hold the discovery sessions (run in each such database)?

```sql
SELECT "ModelVersion", count(*), min("TradeDate"), max("TradeDate") FROM adaptive_sessions GROUP BY 1;
```

## 2. PostgreSQL production configuration (5433)

Separate instance, same PostgreSQL 18 binaries, own data directory, service, credentials, logs and backups.
Both existing `postgresql.conf` files (5432 and scratch) use the defaults `max_connections=100`,
`shared_buffers=128MB`, `max_wal_size=1GB`, and the repository performance figures were taken on the scratch cluster.
**Keep those defaults**; no measurement supports other memory values. Append to
`D:\NiftySignal\postgres\data\postgresql.conf`:

```
port = 5433
listen_addresses = 'localhost'
logging_collector = on
log_directory = 'D:/NiftySignal/diagnostics/postgres'
log_filename = 'postgresql-%a.log'
log_truncate_on_rotation = on
log_rotation_age = 1d
log_line_prefix = '%m [%p] %u@%d '
log_min_duration_statement = 1000
log_lock_waits = on
log_checkpoints = on
```

Unchanged: `fsync`, `synchronous_commit`, `full_page_writes` (on), `work_mem` 4MB, `maintenance_work_mem` 64MB,
`max_connections` 100. Peak connection use is unmeasured and the theoretical pool total exceeds 100: watch
`pg_stat_activity` on Monday and change only on evidence. No firewall rule. 5432 is not changed (it listens on all
addresses today; noted, not part of this work).

## 3. Disk and memory

Owner-reported: C 331.89 GB free, D 156.17 GB free, 32 GB RAM, SSD, UPS. **Whether C and D are separate physical
disks is unknown:**

```powershell
Get-Partition | Where-Object DriveLetter | ForEach-Object { $d = Get-Disk -Number $_.DiskNumber; [pscustomobject]@{Drive=$_.DriveLetter; Disk=$_.DiskNumber; Model=$d.FriendlyName; Type=(Get-PhysicalDisk | Where-Object DeviceId -eq $_.DiskNumber).MediaType} }
```

| Result | Production data | Backups |
|---|---|---|
| Separate disks, D is SSD | `D:\NiftySignal\postgres` (approved structure; research stays on C, so their I/O is separated) | `C:\NiftySignalBackups` |
| Same disk | `D:\NiftySignal\postgres` | `D:\NiftySignal\backups` **plus a copy off this machine**; the same disk protects against mistakes only |
| D is not SSD | move data to `C:\NiftySignal\postgres` | the other drive |

| Demand | Size | Basis |
|---|---|---|
| Initial history copy | about 1 GB | estimate: 43 days x about 46-70 k futures rows x 323 B |
| Ticks per session | 1.28 GB | 3,965,994 ticks (23 Nov) x 322.77 B, owner-reported |
| Planning figure, all databases per session | 2 GB | assumption: margin for observer, ledger, volume bars; measure on Monday |
| 20 sessions | about 40 GB | planning figure; D then holds roughly 60 sessions above the 40 GB threshold |
| WAL | 5 GB reserve | `max_wal_size` 1 GB is a soft limit |
| Temporary files | 10 GB reserve | assumption |
| Backups | two full dumps, worst case each as large as the database | compression ratio unmeasured |
| Service logs | 30 daily files per Host, Observer, Execution | shipped Serilog settings |
| Dashboard `screenshots`, `data\agent-feed` | no automatic deletion found | review weekly |

Free space on the production data volume: **60 GB or more normal; below 40 GB act that day (move backups, plan
space); below 20 GB no session.** No tick purge exists in the services; retention is an open decision.

| Memory | Budget | Basis |
|---|---|---|
| Windows and desktop | 6 GB | assumption |
| Two PostgreSQL clusters | 3 GB | assumption (128 MB shared buffers each plus backends) |
| Observer recovery peak | up to 2 GB | measured 1.9 GB without Top-5; Top-5 benchmark 1.36 GB at 40 contracts, 170 bars; full day with Top-5 never measured |
| Host, Dashboard (with Chromium), Execution | 3 GB | assumption |
| Total | about 14 GB | owner-reported available memory was 15.87 GB on 23 Nov |

Require **8 GB or more available** before starting services. Scratch cluster stopped, no replay, test run, research
query or large copy on weekdays 08:00-15:45. The four services plus PostgreSQL have **never been load tested
together**. UPS: no Windows power setting needs changing; the UPS covers neither the network equipment unless it is
connected to it, nor an unattended shutdown (hybrid sleep enabled, DC sleep 600 s: if the UPS is exposed to Windows
as a battery, an outage could put the PC to sleep after 10 minutes). Check only.

## 4. Roles

| Role | Rights |
|---|---|
| `nse_host` | owner of `niftysignal`, `niftysignal_volume_bars` |
| `nse_observer` | owner of the observer database; SELECT on tick `instruments`, `ticks` |
| `nse_execution` | SELECT tick `instruments`, `ticks` and observer tables; SELECT, INSERT, UPDATE on `pev2` |
| `nse_dashboard` | SELECT on all four; INSERT, UPDATE only on `flattrade_session`, `instruments`, `kill_switch_state`, `adaptive_screenshot_jobs` |
| `postgres` | administration, ledger schema, backups; used by no service |

Derived from code reads and writes; **not exercised against a database**. The Sunday start (runbook) must show no
"permission denied". The older runbook's "Dashboard role read-only" is not correct for this code.

## 5. Provisioning, migration, validation (owner, outside market hours, with approval)

`$pg` below is written out in full so that each line runs alone. Passwords are typed at prompts only.

```powershell
New-Item -ItemType Directory -Force D:\NiftySignal\postgres\data,D:\NiftySignal\diagnostics\postgres,D:\NiftySignal\deployment\history,D:\NiftySignal\deployment\sql,D:\NiftySignal\backups
```
```powershell
icacls D:\NiftySignal\postgres /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-20:(OI)(CI)F' "$($env:USERNAME):(OI)(CI)F"
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\initdb.exe" -D D:\NiftySignal\postgres\data -U postgres -A scram-sha-256 -W -E UTF8
```

Append the section 2 settings, then:

```powershell
icacls D:\NiftySignal\diagnostics\postgres /grant '*S-1-5-20:(OI)(CI)M'
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\pg_ctl.exe" register -N postgresql-nse-prod -D D:\NiftySignal\postgres\data -U "NT AUTHORITY\NetworkService" -S auto
```
```powershell
Start-Service postgresql-nse-prod
```
```powershell
Get-NetTCPConnection -State Listen -LocalPort 5433 | Select-Object LocalAddress,OwningProcess
```

Pass: only `127.0.0.1` / `::1`. Databases and passwords:

```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U postgres -d postgres -f D:\NiftySignal\source\docs\desktop-db\create-databases.sql
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U postgres -d postgres -c '\password nse_host' -c '\password nse_observer' -c '\password nse_execution' -c '\password nse_dashboard'
```

Schema scripts from the final commit (no database connection is used; the commands generated all three scripts from
this worktree on 28 Nov):

```powershell
Set-Location D:\NiftySignal\source; dotnet tool restore; $env:ConnectionStrings__NiftySignalDb='Host=127.0.0.1;Port=1;Database=niftysignal'; foreach($p in @(@('NiftySignal.Persistence','tick'),@('NiftySignal.VolumeBarData','volume'),@('NiftySignal.AdaptiveObserverData','observer'))){ Push-Location $p[0]; dotnet ef migrations script --idempotent --configuration Release -o "D:\NiftySignal\deployment\sql\$($p[1]).sql"; Pop-Location }; Remove-Item Env:\ConnectionStrings__NiftySignalDb; Copy-Item NiftySignal.PaperEngineV2.Data\Sql\pev2-schema.idempotent.sql D:\NiftySignal\deployment\sql\ledger.sql
```
```powershell
Get-ChildItem D:\NiftySignal\deployment\sql\*.sql | ForEach-Object { [IO.File]::WriteAllText($_.FullName, [IO.File]::ReadAllText($_.FullName), (New-Object Text.UTF8Encoding $false)) }
```

Apply each as the owning role:

```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U nse_host -d niftysignal -v ON_ERROR_STOP=1 -q -f D:\NiftySignal\deployment\sql\tick.sql
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U nse_host -d niftysignal_volume_bars -v ON_ERROR_STOP=1 -q -f D:\NiftySignal\deployment\sql\volume.sql
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U nse_observer -d niftysignal_adaptive_observer -v ON_ERROR_STOP=1 -q -f D:\NiftySignal\deployment\sql\observer.sql
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U postgres -d niftysignal_trading -v ON_ERROR_STOP=1 -q -f D:\NiftySignal\deployment\sql\ledger.sql
```

Grants:

```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U postgres -d niftysignal -f D:\NiftySignal\source\docs\desktop-db\grants-tick.sql
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U postgres -d niftysignal_volume_bars -f D:\NiftySignal\source\docs\desktop-db\grants-volume.sql
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U postgres -d niftysignal_adaptive_observer -f D:\NiftySignal\source\docs\desktop-db\grants-observer.sql
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U postgres -d niftysignal_trading -f D:\NiftySignal\source\docs\desktop-db\grants-ledger.sql
```

History copy (reads 5432 only):

```powershell
$env:PGOPTIONS='-c default_transaction_read_only=on'; & "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h localhost -p 5432 -U postgres -d niftysignal_vm_copy -f D:\NiftySignal\source\docs\desktop-db\export-history.sql; Remove-Item Env:\PGOPTIONS
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U nse_host -d niftysignal -f D:\NiftySignal\source\docs\desktop-db\import-history.sql
```
```powershell
$env:PGOPTIONS='-c default_transaction_read_only=on'; & "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h localhost -p 5432 -U postgres -d niftysignal_vm_copy -At -F ',' -f D:\NiftySignal\source\docs\desktop-db\verify-history.sql -o D:\NiftySignal\deployment\history\verify-source.csv; Remove-Item Env:\PGOPTIONS
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U nse_host -d niftysignal -At -F ',' -f D:\NiftySignal\source\docs\desktop-db\verify-history.sql -o D:\NiftySignal\deployment\history\verify-target.csv
```
```powershell
Compare-Object (Get-Content D:\NiftySignal\deployment\history\verify-source.csv) (Get-Content D:\NiftySignal\deployment\history\verify-target.csv); (Select-String '^future-ticks' D:\NiftySignal\deployment\history\verify-target.csv).Count; (Select-String '^score' D:\NiftySignal\deployment\history\verify-target.csv).Count
```

Pass: no differences, `43`, `20`, and no future-ticks day with count 0. **These checks prove the copy, not that the
Observer accepts it**: on 5433 the discovery parity test runs only at the first live start (Monday 09:15). Rehearsal
(release session, 28 Nov): the release tree's `replay-prepare` runs the production
`AdaptiveHistoricalBootstrapService.EnsurePriorSessionsAsync` from the read-only source into scratch databases on
54340; **never point it at 5433**. A successful run against `niftysignal_vm_copy`, together with an identical history
verification, is the evidence available before Monday. Whether such a run has succeeded is not confirmed here; the
scratch cluster holds unpreserved replay evidence, so coordinate with that session before running it.

Integrity of the result:

```powershell
foreach($d in 'niftysignal','niftysignal_volume_bars','niftysignal_adaptive_observer'){ 'SELECT current_database(), count(*) FROM "__EFMigrationsHistory";' | & "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U postgres -d $d -At }
```

The counts must equal the number of migrations in the final commit (this worktree: tick 34, volume 18, observer 21
inserted history rows in the generated scripts).

## 6. Backup, restore, rollback

Backups contain market data and, in the tick database, the broker session: the token table's data is excluded, and
the folder is restricted.

```powershell
icacls D:\NiftySignal\backups /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "$($env:USERNAME):(OI)(CI)F"
```
```powershell
$t=Get-Date -Format yyyyMMdd-HHmm; foreach($d in 'niftysignal','niftysignal_volume_bars','niftysignal_adaptive_observer','niftysignal_trading'){ & "C:\Program Files\PostgreSQL\18\bin\pg_dump.exe" -h 127.0.0.1 -p 5433 -U postgres -Fc --exclude-table-data=flattrade_session -f "D:\NiftySignal\backups\$d-$t.dump" $d; if($LASTEXITCODE){ "FAILED $d"; break }; & "C:\Program Files\PostgreSQL\18\bin\pg_restore.exe" --list "D:\NiftySignal\backups\$d-$t.dump" | Measure-Object | ForEach-Object { "$d entries $($_.Count)" }; Get-FileHash "D:\NiftySignal\backups\$d-$t.dump" | Format-List Hash,Path }
```

psql and pg_dump prompt once per call; adjust the backup path per section 3. After the history load take one set
before first start, then daily after 15:45. Restore proof, into a new name (never over a live database):

```powershell
& "C:\Program Files\PostgreSQL\18\bin\createdb.exe" -h 127.0.0.1 -p 5433 -U postgres -O nse_observer restoretest_observer
```
```powershell
& "C:\Program Files\PostgreSQL\18\bin\pg_restore.exe" -h 127.0.0.1 -p 5433 -U postgres -d restoretest_observer --exit-on-error "D:\NiftySignal\backups\<observer dump>"
```

Compare row counts, then drop only that test database (permanent):

```powershell
& "C:\Program Files\PostgreSQL\18\bin\dropdb.exe" -h 127.0.0.1 -p 5433 -U postgres restoretest_observer
```

`flattrade_session` restores without its row; recreate the seeded row before a login (not tested):

```powershell
'INSERT INTO flattrade_session ("Id","ClientId","IssuedAt","Token") VALUES (1,NULL,NULL,NULL);' | & "C:\Program Files\PostgreSQL\18\bin\psql.exe" -h 127.0.0.1 -p 5433 -U nse_host -d <restored tick database>
```

| Failure | Rollback |
|---|---|
| Provisioning, schema or import fails | nothing else depends on 5433: fix and rerun; `import-history.sql` is one transaction. Dropping a new database is permanent, confirm first |
| Whole instance unwanted | `Stop-Service postgresql-nse-prod`; research (5432) and scratch (54340) were never written |
| Bad data after a session | stop the services, restore the last dump into a new database, verify, then rename |
| Monday cannot be verified | no session |
