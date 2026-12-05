"""Level-5 audit summaries from the replay outputs and the exported CSVs. Standard library only; run with `python -I summarize.py`.
No metric is recalculated here: it counts, groups and reports the stored values and the release calculators' outputs."""
import csv, collections, statistics as st
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
RAW, DER = ROOT / "raw", ROOT / "derived"
rows = lambda p: csv.DictReader(open(p, encoding="utf-8-sig", newline=""))
C = collections.Counter


def write(name, head, data):
    with open(DER / name, "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(head)
        w.writerows(data)


def pct(a, b):
    return round(100 * a / b, 2) if b else ""


def q(values, p):
    v = sorted(values)
    return round(v[min(len(v) - 1, int(p * len(v)))], 3) if v else ""


sess = {r["Id"]: r["TradeDate"] for r in rows(RAW / "adaptive_sessions.csv") if r["ModelVersion"] == "adaptive-fixed13650-v1"}
dates = sorted(sess.values())
atm = {(sess[r["SessionId"]], int(r["BarSeq"])): r for r in rows(RAW / "adaptive_bar_close_atm.csv") if r["SessionId"] in sess}
quality = list(rows(DER / "bar_quality.csv"))

# ---- 1. value classes per session and instrument group
classes, coverage = [], []
for d in dates:
    for grp in ("future", "CE", "PE", "options"):
        g = [r for r in quality if r["date"] == d and (r["instrument"] == grp or (grp == "options" and r["instrument"] != "future"))]
        timed = [r for r in g if float(r["duration_s"]) > 0]
        for metric in ("ofi_state", "micro_state", "depth_state"):
            c = C(r[metric] for r in g)
            ct = C(r[metric] for r in timed)
            classes.append([d, grp, metric.split("_")[0], len(g), c["positive"], c["negative"], c["zero"], c["unavailable"], len(timed), ct["unavailable"],
                            pct(len(g) - c["unavailable"], len(g)), pct(len(timed) - ct["unavailable"], len(timed))])
        ages = [float(r["last_snapshot_age_s"]) for r in timed if r["last_snapshot_age_s"]]
        s = lambda k: sum(int(r[k] or 0) for r in g)
        sec = {k: sum(float(r[k]) for r in g) for k in ("usable_s", "stale_s", "invalid_s", "superseded_s", "nodepth_s", "unobserved_s")}
        total = sum(sec.values())
        coverage.append([d, grp, len(g), len(timed), sum(1 for r in timed if int(r["snapshots"]) == 0), sum(1 for r in timed if int(r["ofi_transitions"]) == 0),
                         s("snapshots"), s("superseded"), s("invalid"), s("repeats"), s("nodepth"), s("feedgaps"), s("ofi_transitions"), s("ofi_bridged"), s("ofi_resets"),
                         *[pct(sec[k], total) for k in sec],
                         sum(1 for r in timed if r["fresh_book_at_close"] == "1"), pct(sum(1 for r in timed if r["fresh_book_at_close"] == "1"), len(timed)),
                         q(ages, .5), q(ages, .95), q(ages, 1)])
write("value_classes.csv", "date,group,metric,rows,positive,negative,zero,unavailable,rows_with_duration,unavailable_with_duration,available_pct_all,available_pct_with_duration".split(","), classes)
write("coverage_manifest_detail.csv", ("date,group,bar_rows,rows_with_duration,timed_rows_without_snapshot,timed_rows_without_ofi_transition,snapshot_events,superseded_markers,invalid_snapshots,repeats_ignored,nodepth_events,feedgap_events,"
      "ofi_transitions,ofi_bridged_transitions,ofi_baseline_resets,usable_time_pct,stale_time_pct,invalid_time_pct,superseded_time_pct,nodepth_time_pct,unobserved_time_pct,timed_rows_fresh_book_at_close,fresh_at_close_pct,"
      "valid_snapshot_age_p50_s,valid_snapshot_age_p95_s,valid_snapshot_age_max_s").split(","), coverage)

# ---- 2. ATM basket contracts (ATM-2..ATM+2, and the union of the three Total baskets)
universe_strikes = {}
for r in rows(RAW / "adaptive_options_depth5_bars.csv"):
    universe_strikes.setdefault(sess[r["SessionId"]], {})[r["Token"]] = (float(r["Strike"]), r["instrument"] if "instrument" in r else r["Side"])
byk = {(r["date"], int(r["bar"]), r["token"]): r for r in quality if r["instrument"] != "future"}
basket = []
for d in dates:
    for name, half in (("atm_basket_10_contracts", 2), ("three_baskets_14_contracts", 3)):
        n = C()
        for (dd, bar), a in atm.items():
            if dd != d or not a["AtmStrike"]:
                continue
            k = float(a["AtmStrike"])
            for token, (strike, _) in universe_strikes[d].items():
                if abs(strike - k) <= half * 50:
                    r = byk[(d, bar, token)]
                    if float(r["duration_s"]) <= 0:
                        continue
                    n["rows"] += 1
                    for m in ("ofi_state", "micro_state", "depth_state"):
                        n[m] += r[m] != "unavailable"
                    n["fresh"] += r["fresh_book_at_close"] == "1"
        basket.append([d, name, n["rows"], pct(n["ofi_state"], n["rows"]), pct(n["micro_state"], n["rows"]), pct(n["depth_state"], n["rows"]), pct(n["fresh"], n["rows"])])
write("basket_coverage.csv", "date,basket,timed_contract_bar_rows,ofi5_available_pct,microdev5_available_pct,depthL5_available_pct,fresh_at_close_pct".split(","), basket)

# ---- 3. window availability and differences between pooled and naive averaging
roll = list(rows(DER / "rolling_values.csv"))
avail = []
nbars = {d: max(b for dd, b in atm if dd == d) for d in dates}
for d in dates:
    for grid in ("futures", "total_lower", "total_atm", "total_upper"):
        for w in ("1", "3", "5", "10", "50", "100", "Day"):
            g = [r for r in roll if r["date"] == d and r["grid"] == grid and r["window"] == w]
            possible = nbars[d] - (0 if w == "Day" else int(w) - 1)
            row = [d, grid, w, "research" if w in ("1", "3") else "production", possible, len(g)]
            for m in ("depthL5", "ofi5", "microdev5"):
                row.append(pct(sum(1 for r in g if r[m] != ""), possible))
            if grid != "futures":
                full = sum(1 for r in g if r["ce_contracts"] == "5" and r["pe_contracts"] == "5")
                row.append(pct(full, possible))
                row.append(round(st.mean(int(r["ce_contracts"]) + int(r["pe_contracts"]) for r in g), 2) if g else "")
                row += ["", ""]
            else:
                diffs = [abs(float(r["depthL5"]) - float(r["naive_mean_depthL5"])) for r in g if r["depthL5"] and r["naive_mean_depthL5"]]
                flips = sum(1 for r in g if r["depthL5"] and r["naive_mean_depthL5"] and (float(r["depthL5"]) > 0) != (float(r["naive_mean_depthL5"]) > 0))
                row += ["", "", q(diffs, .5), flips]
            avail.append(row)
write("rolling_availability.csv", "date,grid,window_bars,window_kind,completed_bar_positions,rows_evaluated,depthL5_available_pct,ofi5_available_pct,microdev5_available_pct,all_10_contracts_depth_pct,mean_depth_contracts,naive_mean_abs_diff_median,naive_mean_sign_differences".split(","), avail)

# ---- 4. ATM sequence
seq = []
for d in dates:
    prev = None
    for b in range(1, nbars[d] + 1):
        a = atm.get((d, b))
        k = a["AtmStrike"] if a else None
        if b == 1 or k != prev:
            seq.append([d, b, k or "", (a or {}).get("UnavailableReason", "no row")])
        prev = k
write("atm_changes.csv", "date,from_bar,close_atm,unavailable_reason".split(","), seq)

# ---- 5. level behaviour (raw rows 09:15-15:30)
tok = list(rows(DER / "raw_token_stats.csv"))
levels, classes_raw = [], []
for d in dates:
    for grp in ("future", "CE", "PE"):
        g = [r for r in tok if r["date"] == d and r["instrument"] == grp]
        s = lambda k: sum(int(r[k]) for r in g)
        n, withd = s("rows"), s("rows") - s("rows_nodepth")
        compared = withd - s("first")
        classes_raw.append([d, grp, len(g), n, s("rows_nodepth"), pct(s("identical"), compared), pct(s("l1_only"), compared), pct(s("deep_only"), compared), pct(s("l1_and_deep"), compared),
                            s("snapshot_events"), s("l1superseded_events"), s("nodepth_events"), *[s(k) for k in g[0] if k.startswith("validity_")],
                            max(float(r["max_row_gap_s"]) for r in g), s("rowgaps_over5s"), max(float(r["max_snapshot_gap_s"]) for r in g), s("snapshotgaps_over5s"),
                            q([float(r["latency_p50_s"]) for r in g], .5), max(float(r["latency_p99_s"]) for r in g), max(float(r["latency_max_s"]) for r in g)])
        for side in ("bid", "ask"):
            for k in range(1, 6):
                p = f"{side}{k}_"
                levels.append([d, grp, side, k, withd, pct(s(p + "empty"), withd), s(p + "zeroqty_priced"), pct(s(p + "price_chg"), compared), pct(s(p + "qty_chg"), compared)])
validity = [k for k in tok[0] if k.startswith("validity_")]
write("level_behaviour.csv", "date,group,side,level,rows_with_depth,empty_level_pct,priced_level_with_zero_qty_rows,price_changed_pct,qty_changed_pct".split(","), levels)
write("raw_row_classes.csv", ("date,group,tokens,rows,rows_without_depth,identical_pct,level1_only_pct,levels2to5_only_pct,level1_and_deeper_pct,snapshot_events,l1superseded_events,nodepth_events," + ",".join(validity)
      + ",max_row_gap_s,row_gaps_over5s,max_snapshot_gap_s,snapshot_gaps_over5s,latency_p50_median_s,latency_p99_worst_s,latency_max_s").split(","), classes_raw)

# ---- 6. manifest
meta = {r["date"]: r for r in rows(DER / "session_replay_meta.csv")}
fut = {r["TradeDate"]: r for r in rows(RAW / "manifest_futures_depth5.csv")}
opt = {r["TradeDate"]: r for r in rows(RAW / "manifest_options_depth5.csv")}
att = {r["date"]: r for r in rows(DER / "attestation_check.csv")}
mm = C()
for r in rows(DER / "parity_summary.csv"):
    mm[r["date"]] += int(r["mismatched"])
man = []
for s in rows(RAW / "manifest_sessions.csv"):
    d = s["TradeDate"]
    if d in meta and s["Id"] == meta[d]["session_id"]:
        m, f, o, a = meta[d], fut[d], opt[d], att[d]
        man.append([d, s["Id"], s["SourceCommitSha"][:7], s["future_bars"], m["raw_rows"], "yes", f["rows"], f["depth_bars"], f["ofi_bars"], o["rows"], o["depth_rows"], o["ofi_rows"], m["universe"],
                    a["bars"], a["replayed_rows_matching_digest"], mm[d], m["atm_unavailable_bars"], "yes"])
    else:
        man.append([d, s["Id"], s["SourceCommitSha"][:7], s["future_bars"], "", "not checked", 0, 0, 0, 0, 0, 0, "", 0, 0, "", "", "no depth5 rows"])
write("session_availability_manifest.csv", "date,session_id,build,future_bars,raw_rows_exported,raw_depth_checked,futures_l5_rows,futures_depth_bars,futures_ofi_bars,option_l5_rows,option_depth_rows,option_ofi_rows,universe_contracts,attested_bars,rows_matching_attestation_after_replay,parity_mismatched_cells,atm_unavailable_bars,has_calculated_l5".split(","), man)

for name in ("coverage_manifest_detail", "value_classes", "basket_coverage", "raw_row_classes", "atm_changes"):
    print("==", name)
    print((DER / f"{name}.csv").read_text())
print("== rolling parity totals")
t = C()
for r in rows(DER / "rolling_parity.csv"):
    kind = "stored_vs_replay" if "replay" in r["check"] else "renumbered_vs_production"
    t[(r["date"], kind, "n")] += int(r["compared"]); t[(r["date"], kind, "bad")] += int(r["mismatched"]); t[(r["date"], kind, "max")] = max(t[(r["date"], kind, "max")], float(r["max_abs_diff"] or 0))
for k in sorted(t, key=str): print(k, t[k])
