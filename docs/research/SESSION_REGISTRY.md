# Prospective research session registry

Implements the owner-approved prospective registry (2026-12-05) as an EXTENSION of the single research-eligibility authority, not a second one.
Code: `tools/ResearchDatasetExport/ProspectiveSessionRegistry.cs`, `RegistryCommands.cs`, hook in `ResearchSessionRegistry.Load`. Tests: `NiftySignal.Tests/Research/ProspectiveRegistryTests.cs`.
Not connected to live startup or shutdown, to production services or to any database.

## Authority order (one source of truth per date)
1. ADR-004 (discovery through 2026-10-01, sealed from 2026-10-05) and the research manifest (`NSE_RESEARCH_MANIFEST`, `nifty-research-dataset-manifest/1`) decide every date the manifest classifies. Unchanged.
2. The registry file (`NSE_RESEARCH_SESSION_REGISTRY`, schema `nifty-research-session-registry/1`) may only ADD sessions: dates after the last manifest-classified date (2026-11-23 in the real manifest), not in any manifest partition, after 2026-10-01.
   A registry entry that touches a classified date, a date at or before the last classified date, or a sealed/reserved date does not get "ignored": the **whole registry is refused** (fail closed).
3. No registry configured: manifest only (as before). Registry configured but missing, unreadable, empty, malformed, with wrong governance dates, a duplicate date, or any invalid entry: **nothing is authorized, including the manifest development sessions**.
4. Unregistered sessions are denied by default. Nothing reclassifies a historical session automatically.

## Entry fields (recorded separately)
`date`, `partition` (development | intermediate_validation | forward_validation | sealed), `authorization` (authorized | proposed | denied; recorded apart from the partition),
`registration_kind` (prospective | retroactive_proposal), `registered_at` (ISO with offset, compared in IST), `purpose` (intended research purpose), `previous_exposure`, `source_availability`,
`data_quality`, `contamination`, `metric_coverage`, `expiry` and `dte` (actual option expiry and days to it), `protocol_version`, `approval_ref`.

## Rules
- `authorized` + `prospective`: `registered_at` must be **before 09:15 IST of the session date** (the offset in the timestamp is honoured; the command uses the machine clock and has no override option).
- `authorized` + `retroactive_proposal`: development only, and needs `approval_ref`; this is the only route for sessions already exposed (30 Nov, 1 Dec), and it stays `proposed` until the owner approves.
- A `sealed` session can never be authorized. `proposed` and `denied` entries record metadata and grant nothing.
- The exporter serves only development sessions. A validation-partition authorization is recorded but grants the exporter nothing; validation evaluations need their own pre-registered flow.
- Entries are append-only: the command never edits or removes an entry, refuses duplicates, and refuses to extend a registry that is already invalid.

## Commands (manifest and registry files only; no market data, no database)
PowerShell, from the repository root, with the owner's manifest path (read only) and a registry file path of the owner's choosing outside the repository:

```powershell
$env:NSE_RESEARCH_MANIFEST = 'D:\Projects\Research-data\nifty_research_v1\dev\manifest_dev.json'
```

```powershell
$env:NSE_RESEARCH_SESSION_REGISTRY = 'D:\Projects\Research-data\nifty_research_v1\session_registry.json'
```

Register a future session before 09:15 IST (creates the file at the first registration):

```powershell
dotnet run -c Release --project tools/ResearchDatasetExport -- register --date 2026-12-08 --purpose "single-session Fixed13650 dataset v3 export" --protocol-version dataset-v3 --expiry 2026-12-10 --dte 2
```

Verify eligibility (several dates allowed; prints ELIGIBLE or DENIED with source and reason):

```powershell
dotnet run -c Release --project tools/ResearchDatasetExport -- verify --date 2026-12-08,2026-12-03,2026-11-30
```

Registering writes only the registry file. I did not create a registry file anywhere.

## Applied 2026-12-05: retroactive development authorization of 2026-11-30 and 2026-12-01
Owner approval: the message "Dataset V3 Real-Data Validation and Final Research Readiness" of 2026-12-05 (recorded as `approval_ref`).
Conflict check before applying: the manifest (`nifty-research-dataset-manifest/1`, last classified date 2026-11-23) lists neither date in any partition, and the reserved or sealed ranges it defines are 2026-10-05..10-09 (intermediate), 2026-10-12..11-23 (forward candidates, 11-04 operational exposure) and the five restricted dates; both dates lie after all of them. No conflict. (ADR-004's "sealed from 2026-10-05" is operationalized by those manifest partitions; no other sealed-date list exists.)
Recorded as: `partition` development, `authorization` authorized, `registration_kind` **retroactive_proposal** (never prospective), `registered_at` = the machine clock when the command ran (2026-12-05 12:03 IST, not backdated, after both sessions), `previous_exposure` = previously examined development sessions (Level-5 audit; 11-30 also Activity Dir Phase 3), not independent validation, `contamination` for 2026-12-01 preserves the degraded-outage classification (feed outage of 75 to 338 s, stored Level-5 with holes) and all earlier exclusions. Actual expiry and DTE were deliberately NOT asserted in the entries: they come from the instrument master in the export.
Registry file (outside Git): `D:\Projects\Research-data\nifty_research_v1\dev\session_registry.json`, created by:
```powershell
dotnet run -c Release --project tools/ResearchDatasetExport -- register-retroactive --date 2026-11-30 --purpose "..." --protocol-version dataset-v3 --approval-ref "..." --previous-exposure "..." --source "..." --quality "..." --contamination "..."
```
`register-retroactive` takes no clock option, refuses a session that has not finished, a classified date, a missing approval reference and a duplicate. Verification result: 2026-09-22 ELIGIBLE (manifest), 2026-10-05 and 2026-11-23 DENIED (manifest), 2026-11-30 and 2026-12-01 ELIGIBLE (registry, retroactive), 2026-12-03, 2026-12-04, 2026-12-08 DENIED (unregistered).

## 2026-12-03 and 2026-12-04
Stay **denied** (unregistered), pending classification review. No recorded research examination was found, but the classification evidence (who looked at what, quality, feed integrity: 4 Dec had FlatTrade/TrueIP feed failures with ticks committed 34 to 138 s late) has not been reviewed. Both would need a reviewed retroactive proposal like the one above, and the 4 Dec feed contamination flagged.

## Not done on purpose
No registry file created; the live startup/shutdown workflow is untouched; no sealed data opened; no manifest edited.
