# Level-5 availability and readiness audit (30 November and 1 December 2026)

Start with `report.md` (verdict in section 1, recommendation in section 13).

| File | Content |
|---|---|
| `report.md` | coverage, quality, parity, windows, session reliability, feasibility, daily export |
| `source-and-persistence-audit.md` | code lifecycle, tables, versions, builds |
| `metric-dictionary.md` | definitions and column notes |
| `phase-3-terminology-erratum.md` | Phase 3 naming correction (original files unchanged) |
| `derived/session_availability_manifest.csv` | every adaptive session and its Level-5 availability |
| `derived/` | parity, attestation, value classes, coverage, level behaviour, cadence, gaps, bar eligibility, window values |
| `scripts/Export-L5.ps1`, `export-l5.sql` | the read-only export that produced the inputs |
| `scripts/replay/` | replay against the release assemblies: `dotnet build scripts/replay/L5Replay.csproj -c Release --artifacts-path <temp>`, then `dotnet <temp>/bin/L5Replay/release/L5Replay.dll <raw> <derived>` |
| `scripts/summarize.py`, `gaps_and_cadence.py` | run with `python -I` after the replay |
| `scripts/daily-export.sql` | draft daily export, not run |

The ZIP excludes the exported inputs (`raw/`), including the raw tick files. It contains no credentials, database dumps or settings. Log excerpts are quoted in the report; no log files are included.
