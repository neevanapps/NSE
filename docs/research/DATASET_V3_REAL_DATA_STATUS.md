# Dataset v3 real-data validation status (2026-12-05)

## What was measured on real data
Only data the owner already exported and the two newly authorized sessions allow: the Level-5 audit's raw depth files `depth_ticks_2026-11-30.csv` and `depth_ticks_2026-12-01.csv` (depth columns only; 3.87 M and 3.79 M rows), classified by `instruments.csv`. Method: stream every row, count rows with five full levels, consecutive distinct snapshots, and which levels changed. In-session = 09:15:00 to 15:30:00. Row counts are rows of the recorded table, not events of the production feed.

| Fact | 2026-11-30 | 2026-12-01 |
|---|---|---|
| Futures depth rows with a book | 45,179 (all five levels full) | 44,826 (all five full); 5 rows without depth |
| Futures consecutive distinct snapshots | 25,303 | 24,839 |
| ... of which level 1 changed | 11,905 | 11,665 |
| ... of which levels 2 to 5 changed | 13,398 | 13,179 |
| Option depth rows with a book | 3,288,893 (all five full) | 3,225,075: 3,116,994 full, 108,081 with 0 to 4 usable levels (3.4 percent) |
| Option consecutive distinct snapshots | 1,625,925 | 1,575,192 |
| ... level 1 changed / levels 2 to 5 changed | 812,955 / 812,970 | 791,651 / 783,833 |
| Spot and VIX rows | no depth (as expected) | no depth |
| Persisted production sidecar (audit manifests) | futures 266 bars, 252 with depth; options 15,960 rows, 15,075 with depth, 15,045 with OFI | futures 268 bars, 264 with depth; options 16,080 rows, 15,707 with depth, 15,655 with OFI |

Findings: (1) both sessions carry genuine five-level books with meaningful movement at levels 2 to 5 (about half of all distinct snapshots change only levels 2 to 5), for futures and options. (2) A change of level 1 and a change of deeper levels almost never occur in the same recorded row: the stream interleaves quote-originated rows (level 1 moves, deeper levels carried) and depth-originated rows; this is why production counts depth-originated rows only, and v3 uses the production feed for exactly that reason. A naive row-to-row comparison would mix them. (3) 2026-12-01 option books are thinner: 3.4 percent of option depth rows lack full five levels (these become `invalid_snapshots` in the production tracker, never zeros). (4) The persisted audit sessions were built by b2cfa74 (30 Nov, session 70) and 491812b (1 Dec, session 72); the replay runs this branch's code.
Source: analysis script run once on the audit raw files (not stored in Git; numbers only).

## What was NOT measured, and why
- The v3 replay on real sessions (Greeks reconstruction, OFI5, MicroDev5, Depth L5, rolling windows, bar-boundary consistency, decision-time ATM mapping, contract counts, zero-duration, gap contamination, window eligibility, the comparison with the persisted L5 values): it needs the frozen raw ticks, which `freeze` reads from the database, and the connection string is the owner's. The daily research export has no raw option ticks or five-level books, and the audit depth files lack trade price, volume and quote fields, so neither can stand in. Commands: `DATASET_V3_EXPORT_RUNBOOK.md`.
- The 15 older sessions: raw depth was NOT verified (not assumed from the schema).
- A scratch PostgreSQL started for the Phase A database tests was refused credentials handling and was stopped and removed.

## Safeguard found and fixed while preparing the commands
`freeze` and `discover` walked every date in the database when `--dates` was omitted, which would have frozen sealed sessions. Both now skip every date outside the authorized set, and `export` refuses a raw root that holds an unauthorized frozen date (test `Export_RefusesARawRootThatHoldsAnUnauthorizedFrozenDate...`). This changes research tooling only.

## Readiness
Code, tests, guards and reports are ready; real-data coverage of v3 stays UNMEASURED until the owner runs steps 1 to 5 of the runbook. Nothing in the composite-score list is declared available on real data yet.
