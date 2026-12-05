#!/usr/bin/env python
"""OWNER-RUN, READ-ONLY extraction of raw ticks for the 15 approved Development sessions.

This script is NOT run by the research agent. The owner runs it in their own terminal with their own database
environment variables (the agent never receives database access or credentials). It:
  * accepts ONLY the 15 approved Development dates (hard-coded and cross-checked against dev/manifest_dev.json);
  * connects read-only (session read-only + server-side default_transaction_read_only) and refuses any database
    other than the local restore named in the manifest;
  * for each date runs bounded, parameterised queries restricted to that date's session window and to the
    instruments needed (futures, spot index, the weekly-expiry NIFTY option chain of that date);
  * writes one SQLite file per date (integer microsecond timestamps, deterministic row order = ticks.Id) plus a
    manifest with row counts, first/last timestamps, instrument identities, checksums and the query version;
  * never writes to the database, never touches other dates.
Environment (set in YOUR terminal, never pass the password on the command line): PGHOST, PGPORT, PGDATABASE, PGUSER, PGPASSWORD.
"""
import argparse, datetime as dt, hashlib, json, os, sqlite3, sys

QUERY_VERSION = "dev-tick-extract-v1"
APPROVED_DATES = ["2026-09-10", "2026-09-11", "2026-09-15", "2026-09-16", "2026-09-17", "2026-09-18", "2026-09-21", "2026-09-22",
                  "2026-09-23", "2026-09-24", "2026-09-25", "2026-09-28", "2026-09-29", "2026-09-30", "2026-10-01"]
IST = dt.timezone(dt.timedelta(hours=5, minutes=30))
DEFAULT_HOME = r"D:\Projects\Research-data\nifty_research_v1"
FIELD_DEFS = {
    "id": "ticks.Id (source row id; deterministic ordering key)", "token": "instrument token", "exchange": "exchange segment as stored",
    "exch_ts_us": "ExchangeTimestamp, integer microseconds since Unix epoch UTC (broker timestamp; whole-second resolution in this feed)",
    "recv_ts_us": "ReceivedAt, integer microseconds since Unix epoch UTC (local receipt time; ordering at sub-second scale is LOCAL, not exchange-verified)",
    "avail_ts_us": "AvailableAt = max(ReceivedAt, ExchangeTimestamp) (the production normaliser's definition; reconstruction input, not stored in source)",
    "ltp": "LastPrice", "volume": "cumulative day volume as stored", "oi": "OpenInterest as stored (nullable)",
    "bid": "best bid price (depth level 1; NULL when the tick carried no depth)", "ask": "best ask price (level 1)",
    "bid_qty": "best bid quantity (level 1)", "ask_qty": "best ask quantity (level 1)"}


def approved_dates(manifest_path):
    with open(manifest_path, encoding="utf-8") as f:
        m = json.load(f)
    if list(m["partitions"]["development"]) != APPROVED_DATES:
        raise SystemExit("REFUSED: the manifest's Development partition differs from the approved 15 dates")
    return m


def check_dates(requested, approved=APPROVED_DATES):
    bad = [d for d in requested if d not in approved]
    if bad:
        raise SystemExit(f"REFUSED: not approved Development dates: {bad}")
    return sorted(set(requested))


def session_window_utc(day):
    """[09:14:00, 15:31:00] IST of the given day, as UTC datetimes (production reader starts one minute before 09:15)."""
    d = dt.date.fromisoformat(day)
    lo = dt.datetime.combine(d, dt.time(9, 14), IST).astimezone(dt.timezone.utc)
    hi = dt.datetime.combine(d, dt.time(15, 31), IST).astimezone(dt.timezone.utc)
    return lo, hi


def us(t):
    """Exact integer microseconds since the Unix epoch (UTC); no float rounding."""
    return None if t is None else int((t.astimezone(dt.timezone.utc) - dt.datetime(1970, 1, 1, tzinfo=dt.timezone.utc)) // dt.timedelta(microseconds=1))


def sha256_file(p):
    h = hashlib.sha256()
    with open(p, "rb") as f:
        for b in iter(lambda: f.read(1 << 20), b""):
            h.update(b)
    return h.hexdigest()


def colmap(cur, table):
    cur.execute("select column_name from information_schema.columns where table_schema = current_schema() and table_name = %s", (table,))
    return {r[0].lower(): r[0] for r in cur.fetchall()}


def q(c, name):
    if name.lower() not in c:
        raise SystemExit(f"REFUSED: expected column {name!r} not found in the source table")
    return '"' + c[name.lower()] + '"'


def main(argv=None):
    ap = argparse.ArgumentParser()
    ap.add_argument("--home", default=os.environ.get("NIFTY_RESEARCH_HOME", DEFAULT_HOME))
    ap.add_argument("--out", help="default: <home>/dev_ticks")
    ap.add_argument("--dates", nargs="*", help="subset of the approved dates (default: all 15)")
    ap.add_argument("--dry-run", action="store_true", help="resolve instruments and count rows per date only; write nothing")
    a = ap.parse_args(argv)
    manifest = approved_dates(os.path.join(a.home, "dev", "manifest_dev.json"))
    dates = check_dates(a.dates or APPROVED_DATES)
    meta = {r["date"]: r for r in manifest["dates"]}
    expected_db = meta[dates[0]]["source_database"]
    import psycopg2
    conn = psycopg2.connect(options="-c default_transaction_read_only=on")
    conn.set_session(readonly=True, autocommit=False)
    cur = conn.cursor()
    cur.execute("select current_database(), current_setting('server_version'), current_setting('default_transaction_read_only')")
    dbname, sver, ro = cur.fetchone()
    if dbname != expected_db:
        raise SystemExit(f"REFUSED: connected to database {dbname!r}; only the local restore {expected_db!r} is approved")
    if ro != "on":
        raise SystemExit("REFUSED: session is not read-only")
    tc, ic = colmap(cur, "ticks"), colmap(cur, "instruments")
    out = a.out or os.path.join(a.home, "dev_ticks")
    if not a.dry_run:
        os.makedirs(out, exist_ok=True)
    report = {"extraction_query_version": QUERY_VERSION, "source_database": dbname, "source_server_version": sver,
              "script_sha256": sha256_file(os.path.abspath(__file__)), "dataset_version": manifest.get("dataset_version"),
              "approved_dates": APPROVED_DATES, "field_definitions": FIELD_DEFS, "dates": {}}
    for day in dates:
        inst = meta[day]["instruments"]
        fut_tok, spot_tok, expiry = str(inst["futures"]["token"]), str(inst["spot"]["token"]), inst["weekly_option_expiry"]
        cur.execute(f'select {q(ic,"Token")}, {q(ic,"TradingSymbol")}, {q(ic,"InstrumentType")}, {q(ic,"OptionType")}, {q(ic,"StrikePrice")}, '
                    f'{q(ic,"ExpiryDate")}, {q(ic,"LotSize")}, {q(ic,"Exchange")} from instruments '
                    f'where {q(ic,"AsOfDate")} = %s and ({q(ic,"Token")} in (%s, %s) or ({q(ic,"Underlying")} = %s and {q(ic,"ExpiryDate")} = %s '
                    f'and {q(ic,"StrikePrice")} is not null))', (day, fut_tok, spot_tok, "NIFTY", expiry))
        rows = cur.fetchall()
        tokens = sorted({r[0] for r in rows} | {fut_tok, spot_tok})
        lo, hi = session_window_utc(day)
        sel = (f'select {q(tc,"Id")}, {q(tc,"Token")}, {q(tc,"Exchange")}, {q(tc,"ExchangeTimestamp")}, {q(tc,"ReceivedAt")}, {q(tc,"LastPrice")}, '
               f'{q(tc,"Volume")}, {q(tc,"OpenInterest")}, bid1_price, bid1_qty, ask1_price, ask1_qty from ticks '
               f'where {q(tc,"Token")} = any(%s) and {q(tc,"ExchangeTimestamp")} >= %s and {q(tc,"ReceivedAt")} >= %s '
               f'and {q(tc,"ExchangeTimestamp")} <= %s and {q(tc,"ReceivedAt")} <= %s order by {q(tc,"Id")}')
        args = (tokens, lo, lo, hi, hi)
        if a.dry_run:
            cur.execute(f"select count(*) from ({sel}) s", args)
            report["dates"][day] = {"instruments": len(rows), "tokens": len(tokens), "rows": cur.fetchone()[0]}
            print(day, report["dates"][day])
            continue
        path = os.path.join(out, f"ticks_{day}.sqlite")
        if os.path.exists(path):
            raise SystemExit(f"REFUSED: {path} already exists (extracts are write-once; move it away to redo)")
        db = sqlite3.connect(path)
        db.executescript("""create table ticks(id integer primary key, token text not null, exchange text, exch_ts_us integer not null, recv_ts_us integer not null,
            avail_ts_us integer not null, ltp real, volume integer, oi integer, bid real, ask real, bid_qty integer, ask_qty integer);
            create table instruments(token text primary key, trading_symbol text, instrument_type text, option_type text, strike real, expiry text, lot_size integer, exchange text);""")
        for r in rows:
            db.execute("insert into instruments values (?,?,?,?,?,?,?,?)", (r[0], r[1], str(r[2]), str(r[3]), None if r[4] is None else float(r[4]),
                                                                              None if r[5] is None else str(r[5]), r[6], str(r[7])))
        sc = conn.cursor(name=f"dev_ticks_{day.replace('-', '')}")
        sc.itersize = 50000
        sc.execute(sel, args)
        n = 0
        while True:
            chunk = sc.fetchmany(50000)
            if not chunk:
                break
            db.executemany("insert into ticks values (?,?,?,?,?,?,?,?,?,?,?,?,?)", [
                (r[0], r[1], str(r[2]), us(r[3]), us(r[4]), max(us(r[3]), us(r[4])), None if r[5] is None else float(r[5]), r[6], r[7],
                 None if r[8] is None else float(r[8]), None if r[10] is None else float(r[10]), r[9], r[11]) for r in chunk])
            n += len(chunk)
        sc.close()
        db.execute("create index ix_ticks_token_avail on ticks(token, avail_ts_us, id)")
        db.execute("create index ix_ticks_avail on ticks(avail_ts_us, id)")
        db.commit()
        first, last = db.execute("select min(avail_ts_us), max(avail_ts_us) from ticks").fetchone()
        per = {t: c for t, c in db.execute("select token, count(*) from ticks group by token")}
        db.close()
        iso = lambda v: None if v is None else dt.datetime.fromtimestamp(v / 1e6, dt.timezone.utc).isoformat()
        report["dates"][day] = {"file": os.path.basename(path), "rows": n, "first_available_utc": iso(first), "last_available_utc": iso(last),
                                "window_utc": [lo.isoformat(), hi.isoformat()], "futures_token": fut_tok, "spot_token": spot_tok,
                                "weekly_expiry": expiry, "instrument_rows": len(rows), "tokens_requested": len(tokens), "rows_per_token": per,
                                "sha256": sha256_file(path)}
        print(day, n, "rows")
    if not a.dry_run:
        with open(os.path.join(out, "MANIFEST_dev_ticks.json"), "w", encoding="utf-8", newline="\n") as f:
            json.dump(report, f, indent=1, sort_keys=True)
        print("manifest written:", os.path.join(out, "MANIFEST_dev_ticks.json"))
    conn.rollback()
    conn.close()
    return 0


if __name__ == "__main__":
    sys.exit(main())
