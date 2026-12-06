# Strategy configuration comparison and reconciliation procedure (release for Monday 7 Dec 2026)

Owner decision (2026-12-06, in chat): **every strategy runs with `maxDailyTrades` 20 and `maxDailyLoss` 10000; this is intentional, not a mistake.** The repository strategy files were changed to that policy in this release (risk values only: no version, quantity, capital, signal or AVG5 change). Quantity (2 lots) and capital (50000) were already uniform and are unchanged; they are not an owner decision made today, so they are listed for VM verification.

## 1. Per-strategy comparison

Columns: D = repository at the deployed baseline `d035940`; Dep = last known deployed state on the desktop according to the Phase A / PFD hand-over notes and the startup script (NOT verified on the desktop); R = this release (verified from the files and by `NiftySignal.ExecutionService --list-strategies`).

| Strategy | Version D → R | Enabled D → R | Lots / capital R | Max trades D / Dep / R | Max loss D / Dep / R | AVG5 parent R | Config hash R (first 16) | Verify on desktop |
|---|---|---|---|---|---|---|---|---|
| PRICE_FLOW_DELTA_5_10 | 1 → 1 | on → on | 2 / 50000 | 20 / 20 / 20 | 10000 / 10000 / 10000 | – | 1015b0441b988df4 | hash equal? |
| PRICE_FLOW_DELTA_5_10_AVG5 | 1 → **2** | on → on | 2 / 50000 | 20 / 20 / 20 | 10000 / 10000 / 10000 | PRICE_FLOW_DELTA_5_10 (new) | 948fc0a8cd89181b | version, hash |
| TOTAL_ACTIVITY_5_10 | 3 → 3 | on → on | 2 / 50000 | 5 / **20** / 20 | 1500 / **10000** / 10000 | – | dd217226e4e232f4 | hash vs VM log |
| TOTAL_ACTIVITY_5_10_AVG5 | 1 → **2** | on → on | 2 / 50000 | 5 / **20** / 20 | 1500 / **10000** / 10000 | TOTAL_ACTIVITY_5_10 (new) | 05209ec4033e758a | version, hash |
| TOTAL_VOTE_5_OF_6 | 3 → **4** | on → on | 2 / 50000 | 5 / **20** / 20 | 1500 / **10000** / 10000 | – | fc89a5918ce1195a | version, hash |
| TOTAL_VOTE_5_OF_6_AVG5 | 1 → **2** | on → on | 2 / 50000 | 5 / **20** / 20 | 1500 / **10000** / 10000 | TOTAL_VOTE_5_OF_6 (new) | 5671347ae646db9f | version, hash |
| TOTAL_VOTE_4_OF_6 | 3 → 3 | **off** → off | 2 / 50000 | 5 / not checked / 20 | 1500 / not checked / 10000 | – | d671a65e2f837500 | present and disabled? |
| FUT_OPT_VOTE_7_OF_9 | – → 1 (new) | – → on | 2 / 50000 | – / – / 20 | – / – / 10000 | – | d2a23775618f33d5 | absent on desktop |
| FUT_OPT_VOTE_7_OF_9_AVG5 | – → 1 (new) | – → on | 2 / 50000 | – / – / 20 | – / – / 10000 | FUT_OPT_VOTE_7_OF_9 | 4d50745b7f11425b | absent on desktop |
| FUT_DEPTH_L5_5_10 | – → 1 (new) | – → on | 2 / 50000 | – / – / 20 | – / – / 10000 | – | 7b0d704fadcd1921 | absent on desktop |
| FUT_DEPTH_L5_5_10_AVG5 | – → 1 (new) | – → on | 2 / 50000 | – / – / 20 | – / – / 10000 | FUT_DEPTH_L5_5_10 | d75ca87016e84558 | absent on desktop |

Evidence for "Dep": `NSE_phaseA_handover_5f33b21_20261205.md` ("the four TOTAL_* files keep maxDailyLoss 10000 and maxDailyTrades 20"), `NSE_pfd_handover_f7a6956_20261201.md` (six enabled at 2 lots, 50000, 20, 10000) and the installed startup script's checks. Those are statements, not a read of the desktop.

Effect of this release's risk change on already-deployed strategies: for the four TOTAL files the repository now equals the owner override, so the deployed risk values do not change; for the disabled `TOTAL_VOTE_4_OF_6` the value is aligned for consistency. Config hashes in the table are the engine's own identity hashes. The engine does **not** enforce the "same version, same hash" immutability rule at start (no production caller passes known hashes), but the project rule is that a changed hash needs a new version. Where a desktop strategy file at the same version has a different config hash from this table (step 3 below), the owner decides: accept (identical effective policy, the usual case for an override that was typed in by hand) or bump the version. Versions were not changed without approval.

Values that **must** be checked on the desktop: every cell in the last column; quantity (lots) and capital of the six deployed strategies; that `TOTAL_VOTE_4_OF_6` is present/disabled; and that nothing else sits in the strategy folder.

## 2. Read-only commands for the owner on the desktop (production is the owner's Windows desktop, not a VM) (PowerShell, elevated not required)

They read strategy files (no credentials in them), the Execution section of the local settings (no connection strings or tokens are in that section) and service/task metadata. They change nothing.

1. Strategy files as deployed (id, version, enabled, lots, capital, max trades, max loss, AVG5 parent, SHA-256 of the file):

```powershell
Get-ChildItem 'D:\NiftySignal\app\Execution\paper-engine-v2-strategies\execution-service' -Filter *.json | ForEach-Object { $s = Get-Content -Raw $_.FullName | ConvertFrom-Json; [pscustomobject]@{ File = $_.Name; Id = $s.strategyId; Version = $s.version; Enabled = $s.enabled; Lots = $s.quantity.lots; Capital = $s.capital.virtualCapital; MaxTrades = $s.risk.maxDailyTrades; MaxLoss = $s.risk.maxDailyLoss; Avg5Parent = $s.avg5Parent; Sha256 = (Get-FileHash $_.FullName).Hash } } | Export-Csv "$env:USERPROFILE\Desktop\desktop-strategies.csv" -NoTypeInformation
```

2. The configuration the running Execution process actually loaded (engine config hash per strategy, from its latest log):

```powershell
Get-ChildItem 'D:\NiftySignal\app\Execution\logs\*.log' | Sort-Object LastWriteTime -Descending | Select-Object -First 1 | ForEach-Object { Select-String -Path $_.FullName -Pattern 'Strategy "?[A-Z0-9_]+"? v\d+' } | ForEach-Object { $_.Line } | Out-File "$env:USERPROFILE\Desktop\desktop-loaded-strategies.txt"
```

3. The Execution settings section only (never the whole file), and the names of the other top-level sections:

```powershell
$l = Get-Content -Raw 'D:\NiftySignal\app\Execution\appsettings.Local.json' | ConvertFrom-Json; $l.PSObject.Properties.Name -join ', '; $l.Execution | ConvertTo-Json -Depth 5
```

4. Services and scheduled tasks that touch NiftySignal (names, states, triggers, no arguments):

```powershell
Get-CimInstance Win32_Service -Filter "Name like 'NiftySignal%'" | Select-Object Name, StartMode, State
```

```powershell
Get-ScheduledTask | Where-Object { ($_.Actions | ForEach-Object { "$($_.Execute) $($_.Arguments)" }) -match 'NiftySignal|Start-PaperSession' } | Select-Object TaskName, State, @{ n = 'Starts'; e = { ($_.Triggers | ForEach-Object { $_.StartBoundary }) -join ', ' } }
```

5. Installed startup script, time zone and free disk:

```powershell
Get-FileHash 'D:\NiftySignal\deployment\rehearsal\Start-PaperSession.ps1' | Select-Object Hash; (Get-TimeZone).Id; Get-PSDrive D | Select-Object Used, Free
```

## 3. Reconciliation procedure (owner-run, before deployment)

1. On the build machine, from the release package: `NiftySignal.ExecutionService.exe --list-strategies` (reads the packaged folder, no database) and `New-ReleaseManifest.ps1` (writes `release-manifest.json`; prints its SHA-256).
2. Run the commands of section 2 on the desktop; copy the two files to the build machine.
3. Compare per strategy: (a) desktop config hash (step 2 output) vs `--list-strategies` hash. **Equal**: effective config identical, nothing to reconcile. **Different**: compare the desktop CSV with the release values; if only the file formatting differs, the hash would be equal, so a different hash means a real setting differs: list which one.
4. Decide each difference (owner): the owner-approved policy is quantity 2 lots, capital 50000, 20 trades, 10000 loss for all; anything else the desktop carries is an unapproved override: stop and decide. A same-version change is accepted or the version is bumped (then rebuild the package and the manifest).
5. Deploy only the strategy files named in the release manifest, file by file, never the folder blindly; remove nothing else from the desktop folder without comparing. Any extra file in the desktop folder makes the startup script stop (by design): decide to remove it (archive a copy first) or add it to a new release.
6. Pin the manifest hash in `Start-PaperSession.ps1` (`ReleaseManifestHash`) and install the script; run `Start-PaperSession.ps1 -CheckOnly` (read-only) before the session.
