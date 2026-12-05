"""Bar eligibility against receive gaps, five-level snapshot cadence, and attestation write lag. Standard library only: `python -I gaps_and_cadence.py`."""
import csv, collections
from datetime import datetime, timedelta, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
RAW, DER = ROOT / "raw", ROOT / "derived"
rows = lambda p: csv.DictReader(open(p, encoding="utf-8-sig", newline=""))
IST = timezone(timedelta(hours=5, minutes=30))
LIMIT = 5.0  # the production depth freshness limit, used here as the reporting threshold for receive gaps


def ts(s):
    return datetime.fromisoformat(s if "+" in s else s + "+05:30")


def q(v, p):
    v = sorted(v)
    return round(v[min(len(v) - 1, int(p * len(v)))], 3) if v else ""


sess = {r["Id"]: r["TradeDate"] for r in rows(RAW / "adaptive_sessions.csv") if r["ModelVersion"] == "adaptive-fixed13650-v1"}
gaps = [(r["date"], r["scope"], ts(r["from_ist"]), ts(r["to_ist"]), float(r["gap_s"])) for r in rows(DER / "raw_gaps.csv")]
out = []
for r in rows(RAW / "adaptive_future_bars.csv"):
    if r["SessionId"] not in sess:
        continue
    d = sess[r["SessionId"]]
    a, b = ts(r["StartAvailableAtUtc"]), ts(r["EndAvailableAtUtc"])
    hit = [g for g in gaps if g[0] == d and g[4] > LIMIT and g[2] < b and g[3] > a]
    longest = max((g[4] for g in hit), default=0)
    state = "zero_duration" if float(r["DurationSeconds"]) == 0 else "gap_over_60s" if longest > 60 else "gap_over_5s" if hit else "clean"
    out.append([d, r["BarSeq"], a.astimezone(IST).strftime("%H:%M:%S.%f")[:-3], b.astimezone(IST).strftime("%H:%M:%S.%f")[:-3], r["DurationSeconds"], longest or "", state])
with open(DER / "bar_gap_eligibility.csv", "w", newline="", encoding="utf-8") as f:
    w = csv.writer(f)
    w.writerow("date,bar,start_ist,end_ist,duration_s,longest_overlapping_receive_gap_s,state".split(","))
    w.writerows(out)
print(collections.Counter((r[0], r[6]) for r in out))
for r in out:
    if r[6].startswith("gap"):
        print(r)

# attestation write time minus bar end
lag = collections.defaultdict(list)
for r in rows(DER / "bar_quality.csv"):
    if r["instrument"] == "CE" and r["insert_lag_s"]:
        lag[r["date"]].append((float(r["insert_lag_s"]), int(r["bar"])))
for d, v in lag.items():
    per_bar = dict((b, s) for s, b in v)
    print(d, "attestation lag p50/p95/max", q(per_bar.values(), .5), q(per_bar.values(), .95), q(per_bar.values(), 1), "bars over 30 s:", sorted(b for b, s in per_bar.items() if s > 30))

# worst contracts
stats = list(rows(DER / "raw_token_stats.csv"))
for d in sorted({r["date"] for r in stats}):
    worst = sorted((r for r in stats if r["date"] == d), key=lambda r: -float(r["max_snapshot_gap_s"]))[:5]
    print(d, [(r["symbol"], r["max_snapshot_gap_s"], r["validity_EmptyTopOfBook"], r["snapshot_events"]) for r in worst])

# five-level snapshot cadence: time between rows whose levels 2-5 differ from the token's previous row (future and the contracts nearest the opening centre)
cad = []
for sid, d in sess.items():
    s = next(r for r in rows(RAW / "adaptive_sessions.csv") if r["Id"] == sid)
    centre = int(next(r for r in rows(RAW / "adaptive_bar_close_atm.csv") if r["SessionId"] == sid and r["BarSeq"] == "1")["AtmStrike"])
    wanted = {s["FutureToken"]: "future"}
    for r in stats:
        if r["date"] == d and r["symbol"].endswith((f"C{centre}", f"P{centre}")):
            wanted[r["token"]] = r["symbol"]
    prev, last, iv, same_msg = {}, {}, collections.defaultdict(list), collections.Counter()
    with open(RAW / f"depth_ticks_{d}.csv", encoding="utf-8") as f:
        h = {n: i for i, n in enumerate(f.readline().strip().split(","))}
        deep = [h[f"{side}{k}_{x}"] for side in ("bid", "ask") for k in range(2, 6) for x in ("price", "qty")]
        for line in f:
            v = line.rstrip("\n").split(",")
            name = wanted.get(v[h["Token"]])
            if not name:
                continue
            t = ts(v[h["ReceivedAt"]])
            if not ("09:15" <= t.astimezone(IST).strftime("%H:%M") < "15:30"):
                continue
            key = tuple(v[i] for i in deep)
            if name in prev and key != prev[name]:
                if name in last:
                    iv[name].append((t - last[name]).total_seconds())
                last[name] = t
            prev[name] = key
    for name, v in iv.items():
        cad.append([d, name, len(v) + 1, q(v, .1), q(v, .5), q(v, .9), q(v, .99), q(v, 1)])
with open(DER / "snapshot_cadence.csv", "w", newline="", encoding="utf-8") as f:
    w = csv.writer(f)
    w.writerow("date,instrument,deeper_level_changes,interval_p10_s,interval_p50_s,interval_p90_s,interval_p99_s,interval_max_s".split(","))
    w.writerows(cad)
for r in cad:
    print(r)
