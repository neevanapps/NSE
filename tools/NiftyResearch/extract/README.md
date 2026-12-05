# Development tick extraction (owner-run, read-only)

The research agent does **not** run this and never receives database access. You run it in your own PowerShell terminal.

## What it does
For the 15 approved Development dates only (hard-coded and cross-checked against `dev/manifest_dev.json`): reads the futures token, the spot index token and the
weekly-expiry NIFTY option chain of that date from the local restore (`niftysignal_vm_copy`), restricted to 09:14-15:31 IST, read-only, ordered by `ticks.Id`,
and writes one SQLite file per date plus `MANIFEST_dev_ticks.json` (row counts, first/last timestamps, instrument identities, field definitions, query
version, script hash, per-file SHA-256). It refuses any other date, any other database name, a non-read-only session, and overwriting an existing file.

## Steps (your terminal, not the agent's)
1. Confirm the database is the local restore and set the connection in the *session environment only* (type the password yourself; do not paste it anywhere):
```powershell
$env:PGHOST = "localhost"; $env:PGPORT = "5432"; $env:PGDATABASE = "niftysignal_vm_copy"; $env:PGUSER = "<your read-only or normal user>"
$env:PGPASSWORD = Read-Host -AsSecureString | ConvertFrom-SecureString -AsPlainText   # PowerShell 7; in 5.1 type: $env:PGPASSWORD = "<password>"
```
(`pgpass.conf` is NTFS-denied for your account on purpose; use the environment variable. Do not weaken that ACL.)
2. Dry run (counts only, writes nothing, ~minutes):
```powershell
python D:\Projects\NSE\tools\NiftyResearch\extract\extract_dev_ticks.py --dry-run
```
3. Real extraction (expect tens of millions of rows in total; allow time and a few GB of disk):
```powershell
python D:\Projects\NSE\tools\NiftyResearch\extract\extract_dev_ticks.py
```
Output: `D:\Projects\Research-data\nifty_research_v1\dev_ticks\ticks_<date>.sqlite` and `MANIFEST_dev_ticks.json`.
4. Clear the credential from the session:
```powershell
Remove-Item Env:PGPASSWORD
```
5. Tell the agent it is done. The agent will verify the manifest, checksums and date isolation (`verify-ticks`) before using anything.

## Optional: use a read-only database role
If you prefer, create a role with `SELECT` on `ticks` and `instruments` only and use it as `PGUSER`. The script also forces `default_transaction_read_only=on`.

## Notes
* `ReceivedAt` is local receipt time; `ExchangeTimestamp` has whole-second resolution. Sub-second ordering in the extract is local-observation ordering.
* `avail_ts_us = max(ReceivedAt, ExchangeTimestamp)` reproduces the production `AvailableAt` (`AdaptiveIncrementalTickNormalizer`).
* The extract is write-once. To redo a date, move its file away first.
