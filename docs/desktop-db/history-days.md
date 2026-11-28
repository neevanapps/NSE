# History subset scripts (desktop production database)

**Untested: never run against any database.** Run order and commands: `../NSE_DESKTOP_DATABASE_20261130.md` section 5.

| File | Run against | Effect |
|---|---|---|
| `export-history.sql` | source (5432, research copy), session forced read-only | writes three CSV files |
| `import-history.sql` | new `niftysignal` on 5433, empty tables | loads them, resets identity sequences |
| `verify-history.sql` | both | counts per day; the two outputs must be identical |
| `create-databases.sql` | 5433 as `postgres` | four roles and databases |
| `grants-*.sql` | 5433 as `postgres`, after the schema scripts | minimum permissions |

The day set is: the 13 frozen `adaptive-v1` discovery sessions (8-25 September) plus the latest 30 days before
30 November that have a NIFTY future in `instruments`. The date `2026-11-30` is written into the queries.
