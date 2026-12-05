# Dataset v3 export runbook (17 authorized development sessions; owner runs these, one at a time)

Nothing here was run by the assistant: the freeze step needs a database connection string that only the owner holds, and nothing was bypassed.
Rules: Fixed13650 futures volume bars only. Read-only transactions (the tool sets `SET TRANSACTION READ ONLY` and rolls back). Run outside market hours (a weekend is fine; the production cluster must not be loaded during 09:00 to 15:45 IST).
Sessions: the 15 manifest development sessions (2026-09-10 .. 2026-10-01) and, by the owner's retroactive authorization of 2026-12-05, 2026-11-30 and 2026-12-01 (previously examined development sessions, not independent validation; 2026-12-01 keeps its degraded-outage classification).
Nothing is exported for any other date: since this change `freeze` and `discover` skip every unauthorized date even without `--dates`, and `export` refuses a raw root that holds one.
Do not point `--raw` at the older dataset-v2 raw folder: it may hold unauthorized dates and the export refuses such a root.

## 0. Once, in the research worktree
```powershell
Set-Location 'C:\Users\user\NiftySignal-work\consolidation-20261205\research-wt'
```
```powershell
$env:NSE_RESEARCH_MANIFEST = 'D:\Projects\Research-data\nifty_research_v1\dev\manifest_dev.json'
```
```powershell
$env:NSE_RESEARCH_SESSION_REGISTRY = 'D:\Projects\Research-data\nifty_research_v1\dev\session_registry.json'
```
```powershell
dotnet build tools/ResearchDatasetExport -c Release
```
Eligibility of all 17 (expect 17 ELIGIBLE), and 3 and 4 Dec (expect DENIED):
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- verify --date 2026-09-10,2026-09-11,2026-09-15,2026-09-16,2026-09-17,2026-09-18,2026-09-21,2026-09-22,2026-09-23,2026-09-24,2026-09-25,2026-09-28,2026-09-29,2026-09-30,2026-10-01,2026-11-30,2026-12-01,2026-12-03,2026-12-04
```

## 1. Freeze the 15 older sessions (research restore of the production copy; read-only)
Set the connection string for the research cluster restore (database `niftysignal_vm_copy`); use a read-only login if you have one. The value is never printed or stored by the tool.
```powershell
$env:ConnectionStrings__NiftySignalDb = '<your read-only connection string to niftysignal_vm_copy>'
```
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- freeze --out D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3 --dates 2026-09-10,2026-09-11,2026-09-15,2026-09-16,2026-09-17,2026-09-18,2026-09-21,2026-09-22,2026-09-23,2026-09-24,2026-09-25,2026-09-28,2026-09-29,2026-09-30,2026-10-01
```
Each date writes `raw\<date>\ticks.jsonl.gz` and a manifest with row counts and SHA-256. The folder stays outside Git.

## 2. Freeze 2026-11-30 and 2026-12-01 (the production database on this machine, read-only, bounded to those two days, outside market hours)
The daily research export and the Level-5 audit raw files cannot replace this step: the daily export carries no raw option ticks and no five-level books, and the audit's depth files carry depth columns only (no trade price, volume or quote fields).
```powershell
$env:ConnectionStrings__NiftySignalDb = '<your read-only connection string to the production database niftysignal on port 5433>'
```
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- freeze --out D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3 --dates 2026-11-30,2026-12-01
```
```powershell
Remove-Item Env:\ConnectionStrings__NiftySignalDb
```
Expect about 3.8 million rows per session for these two days (about 1.3 GB of database rows per day; compressed on disk).

## 3. Smoke export of one session (separate output folder; reads the common raw root, which now holds authorized dates only)
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- export --out D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3_smoke --raw D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3\raw --dates 2026-09-22 --quick
```
Open `days\2026-09-22\nifty_2026-09-22_session_metadata_v3.json` and `checks.md` before continuing.

## 4. The real export (all 17 in one run; exports never overwrite, so run it once)
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- export --out D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3 --dates 2026-09-10,2026-09-11,2026-09-15,2026-09-16,2026-09-17,2026-09-18,2026-09-21,2026-09-22,2026-09-23,2026-09-24,2026-09-25,2026-09-28,2026-09-29,2026-09-30,2026-10-01,2026-11-30,2026-12-01
```
The full run includes the causal-prefix replay checks and can take a long time: leave it running; it fails closed on any check failure and says which.

## 5. Reports (offline, files only)
Consolidated coverage matrix from every `session_metadata_v3.json` and rolling-window file:
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- matrix --root D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3 --out D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3\reports
```
Replay versus the persisted production sidecar for the two sessions that have one (the audit folder is read-only input):
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- compare-l5 --root D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3 --audit D:\NiftySignal\research\L5-audit\2026-12-01\raw --date 2026-11-30 --out D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3\reports
```
```powershell
dotnet run -c Release --no-build --project tools/ResearchDatasetExport -- compare-l5 --root D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3 --audit D:\NiftySignal\research\L5-audit\2026-12-01\raw --date 2026-12-01 --out D:\Projects\Research-data\nifty_research_v1\dev\dataset_v3\reports
```
Send back only `reports\*.md|csv`, the `checks.md` files and the `session_metadata_v3.json` files (numbers and metadata, no ticks); I will not read the raw folders.

## Reading the parity result
The persisted rows for 30 Nov came from the live Observer built from release b2cfa74 (session 70) and for 1 Dec from 491812b (session 72); the replay runs the code of this branch (d035940 production code). A differing cell is therefore not automatically a defect: list each difference, determine whether it is a version difference, a feed-gap/ordering difference or a real error, and do not proceed with the affected metric until it is explained.
