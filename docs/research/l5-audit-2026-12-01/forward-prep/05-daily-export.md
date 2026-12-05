# Daily research export: review notes, dictionary, storage

Script: `scripts/daily-export/Export-DailyResearch.ps1`. **For your review; never executed and not syntax-checked** (the parser check was refused by the automatic permission check). Not wired into shutdown, startup or any task. It supersedes the draft `../scripts/daily-export.sql`.

```powershell
D:\NiftySignal\research\L5-audit\2026-12-01\forward-prep\scripts\daily-export\Export-DailyResearch.ps1 -TradeDate 2026-12-01
```

## Safeguards

| Requirement | How |
|---|---|
| Read-only | `default_transaction_read_only=on` and one `REPEATABLE READ READ ONLY` transaction per database (snapshots of the three databases are separate) |
| Outside market hours | refuses weekdays 09:00 to 15:45 IST and unfinished dates |
| Bounded, indexed | SessionId keys; `ticks (Token, ExchangeTimestamp)`; paper tables by date; 180 s statement and 2 s lock timeouts. The gap window functions sort one day of ticks: expect seconds to minutes |
| No overwrite | refuses if the date folder or `.partial` exists; renames on success |
| Secrets | no settings read, password handled only by psql; log lines are allow-listed then redacted (URLs, secret assignments, bot tokens, IP addresses, long strings). **Check `health_log_lines.csv` once by eye on the first run** |
| Independent | needs PostgreSQL and psql only |

Review point: it connects as `postgres`; a dedicated read-only role would be better and is a database change for you to decide.

## Output dictionary (`D:\NiftySignal\research\daily\<date>\`)

| File | Grain | Content |
|---|---|---|
| `adaptive_sessions.csv` | session | identity, build branch/commit/time, future, expiry, bar volume, ATM rule, option universe |
| `adaptive_future_bars.csv` | bar | boundaries, source tick ids, OHLC, volume, Strict/Enriched volumes, OI, quote |
| `adaptive_futures_supplemental_bars.csv`, `adaptive_options_supplemental_bars.csv`, `adaptive_session_supplemental.csv` | bar / session | futures Level-1 TOB, MicroDev, OFI; option summaries |
| `adaptive_option_band_bars.csv` | bar, side | strategy centre and band |
| `adaptive_option_strike_bars.csv` | bar, contract | price, quantity, Strict/Enriched, OI, IV, Delta, Vega, activity, Level-1 values |
| `adaptive_bar_close_atm.csv` | bar | close ATM and reason if unavailable |
| `adaptive_futures_depth5_bars.csv`, `adaptive_options_depth5_bars.csv` | bar / contract | five-level event sums, counts, transitions, coverage seconds (definitions: `../metric-dictionary.md`) |
| `adaptive_strike_attestation.csv`, `adaptive_options_depth5_attestation.csv`, `adaptive_bar_publications.csv` | bar | integrity digests and publication state |
| `adaptive_projection_health.csv`, `adaptive_observer_runtime.csv` | event / state | operational health |
| `pev2_opportunities.csv` | strategy, bar | decision, reason, order result, entries allowed |
| `pev2_events.csv` | ledger event | intents, orders, fills, partial and full exits, rejections (payload JSON) |
| `pev2_execution_journal.csv` | engine input | quotes and safety state behind each step |
| `pev2_gaps.csv`, `pev2_strategy_configs.csv` | gap / config | frame sequence gaps; canonical config for each hash used |
| `instruments.csv` | contract | identities |
| `future_ticks.csv` | futures tick | id, times, last price, cumulative volume, OI, best bid/ask (one token) |
| `receive_gaps.csv` | pause | all tokens over 2 s; future over 3 s; 09:15 to 15:30 |
| `token_minutes.csv` | token, minute | row count, first and last receipt |
| `health_log_lines.csv` | log line | redacted service health lines |
| `manifest.json` | export | session identity, config hashes, rows, bytes, SHA-256, checks, grade |

Grades: `complete`; `degraded_short_gaps` (a pause over 5 s); `degraded_outage` (over 60 s); `incomplete` (a check failed: row counts against bars x contracts, contiguous sequence, verified publications, open paper quantity zero, last bar after 15:20). A grade describes inputs; the per-bar eligibility rules still apply. Not included: raw option ticks and raw five-level books, so five-level values cannot be replayed from this export alone.

## Storage assessment (lightweight measurements, 1 Dec evening)

| Item | Figure | Basis |
|---|---|---|
| Tick table | 3.22 GB, about 9.30 M estimated rows, about 346 bytes per row | `raw/size_ticks.csv` |
| Whole market database | 3.25 GB | same |
| Tick growth | 30 Nov +557 MB; 1 Dec +1,134 MB (start-of-day to 15:35) | Host log size lines |
| Tick growth by rows | about 3.8 M rows/day x 346 B = about 1.3 GB | estimate; reuse of free space can lower the measured figure |
| Observer database | adaptive tables 47 MB in total for about 1.5 sessions of rows: roughly 25 to 30 MB/session | size export |
| Paper database | not measured (30 Nov exported journal 10 MB) | file size |
| Free disk | D: about 144 GiB; C: about 296 GiB | `df` |
| Daily export | about 30 to 40 MB uncompressed (journal about 10, strike rows 7, futures ticks about 5, five-level 4, rest under 10); about 8 to 10 GB per 250 sessions | estimated from existing exports; confirm on first run |

At 0.6 to 1.4 GB/day, 144 GiB is roughly 110 to 270 sessions **if** the database lives on D:. The PostgreSQL data directory location was not checked. No retention or deletion is implemented or proposed here.
