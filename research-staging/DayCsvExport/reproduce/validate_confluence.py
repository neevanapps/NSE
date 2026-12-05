#!/usr/bin/env python3
"""Independent validation of the fixed-contract confluence export (v2).

Pure Python 3 standard library. It reads ONLY the exported CSV files (never the market data or the exporter code) and recomputes:
  * per token-bar identities (ofi = bid side + ask side, MicroDev dwell seconds, strict/enriched conservation, OI change),
  * every fixed-basket aggregate from the per-contract member rows (sums; equal-weight MicroDev mean; all-members-valid rule),
  * CE-minus-PE,
  * every 3/5/10-bar window mean / sum, readiness and sample count of every series in fixed_signal_metrics_wide.csv,
  * the plain algebraic diagnostics.
Usage:
  python validate_confluence.py --package <unzipped package dir> [--zip <output zip>] [--tolerance 1e-9]
With --zip it also writes independent_validation_report.json, output_checksums_sha256.json and zips the package.
"""
import argparse
import csv
import hashlib
import json
import math
import os
import re
import sys
import zipfile

WINDOWS = (3, 5, 10)
RAW = ("strict_delta", "enriched_delta", "microdev", "ofi", "oi_change")
SUMS = ("strict_buy", "strict_sell", "strict_unknown", "enriched_buy", "enriched_sell", "enriched_unknown", "ofi_bid_side", "ofi_ask_side", "ofi_abs_sum", "md_pos_s", "md_neg_s", "md_zero_s", "md_usable_s")
LONG_COL = {
    "strict_delta": ("strict_delta", "strict"), "enriched_delta": ("enriched_delta", "enriched"), "microdev": ("microdev_tw", "microdev"), "ofi": ("ofi", "ofi"), "oi_change": ("oi_change", "oi"),
    "strict_buy": ("strict_buy", "strict"), "strict_sell": ("strict_sell", "strict"), "strict_unknown": ("strict_unknown", "strict"),
    "enriched_buy": ("enriched_buy", "enriched"), "enriched_sell": ("enriched_sell", "enriched"), "enriched_unknown": ("enriched_unknown", "enriched"),
    "ofi_bid_side": ("ofi_bid_side", "ofi"), "ofi_ask_side": ("ofi_ask_side", "ofi"), "ofi_abs_sum": ("ofi_abs_sum", "ofi"),
    "md_pos_s": ("microdev_pos_s", "microdev"), "md_neg_s": ("microdev_neg_s", "microdev"), "md_zero_s": ("microdev_zero_s", "microdev"), "md_usable_s": ("microdev_usable_s", "microdev"),
}


def read(path):
    with open(path, newline="", encoding="utf-8") as f:
        return list(csv.DictReader(f))


def num(x):
    if x is None or x == "":
        return None
    try:
        return float(x)
    except ValueError:
        return None


def flag(x):
    return x == "true"


class Stat:
    def __init__(self):
        self.n = 0
        self.bad = 0
        self.maxdiff = 0.0
        self.first_bad = None

    def cmp(self, expected, got, tol, where):
        self.n += 1
        if expected is None or got is None:
            ok = expected is None and got is None
        else:
            d = abs(expected - got)
            self.maxdiff = max(self.maxdiff, d)
            ok = d <= tol * max(1.0, abs(expected), abs(got))
        if not ok:
            self.bad += 1
            if self.first_bad is None:
                self.first_bad = f"{where}: expected {expected} got {got}"

    def eq(self, ok, where):
        self.n += 1
        if not ok:
            self.bad += 1
            if self.first_bad is None:
                self.first_bad = where

    def as_dict(self):
        return {"compared": self.n, "mismatches": self.bad, "max_abs_difference": self.maxdiff, "first_mismatch": self.first_bad}


def validate_day(day_dir, tol):
    date = os.path.basename(day_dir)
    long_rows = read(os.path.join(day_dir, "fixed_contract_metrics_long.csv"))
    wide_rows = read(os.path.join(day_dir, "fixed_signal_metrics_wide.csv"))
    anchor_rows = read(os.path.join(day_dir, "fixed_basket_anchor.csv"))
    stats = {k: Stat() for k in ("token_identities", "oi_change", "basket_aggregates", "cemp", "windows", "ratio_diagnostics", "window_ready_flags")}
    # ---- token-level identities
    for r in long_rows:
        where = f"{date} bar {r['bar_seq']} token {r['token']}"
        if flag(r["ofi_valid"]):
            stats["token_identities"].eq(int(float(r["ofi"])) == int(float(r["ofi_bid_side"])) + int(float(r["ofi_ask_side"])), where + " ofi split")
            stats["token_identities"].eq(abs(float(r["ofi"])) <= float(r["ofi_abs_sum"]) + 1e-9, where + " |ofi|<=abs_sum")
        if flag(r["microdev_valid"]):
            stats["token_identities"].cmp(float(r["microdev_usable_s"]), float(r["microdev_pos_s"]) + float(r["microdev_neg_s"]) + float(r["microdev_zero_s"]), tol, where + " dwell")
        stats["token_identities"].eq(flag(r["strict_valid"]) == (int(r["strict_buy"]) + int(r["strict_sell"]) + int(r["strict_unknown"]) == int(r["trade_volume"]) and flag(r["token_observed_by_bar_end"])), where + " strict conservation")
        stats["token_identities"].eq(int(r["enriched_buy"]) + int(r["enriched_sell"]) + int(r["enriched_unknown"]) == int(r["trade_volume"]), where + " enriched conservation")
        if r["oi_open"] != "" and r["oi_close"] != "":
            stats["oi_change"].cmp(float(r["oi_close"]) - float(r["oi_open"]), num(r["oi_change"]), tol, where + " oi_change")
        else:
            stats["oi_change"].eq(r["oi_change"] == "", where + " oi_change must be empty")
    # ---- baskets from the anchor file
    baskets = {}
    for a in anchor_rows:
        if a["available"] != "true":
            continue
        key = a["basket"]
        side = a["side"].lower()
        baskets.setdefault(key, {"ce": [], "pe": []})[side].append(a["token"])
    by_bar = {}
    for r in long_rows:
        by_bar.setdefault(int(r["bar_seq"]), {})[r["token"]] = r
    bars = sorted(by_bar)
    wide_by_bar = {int(w["bar_seq"]): w for w in wide_rows}
    known = {b: flag(wide_by_bar[b]["fixed_basket_known_at_bar_end"]) for b in bars}
    series = {}  # name -> list of Optional[float] over bars (as exported in the wide file)
    for name in wide_rows[0].keys():
        series[name] = [num(wide_by_bar[b][name]) for b in bars]
    recomputed = {}
    for key, sides in baskets.items():
        for side, tokens in sides.items():
            for metric in RAW + SUMS:
                col, group = LONG_COL[metric]
                name = f"fixed_{key}_{side}_{metric}"
                if name not in series:
                    continue
                vals = []
                for b in bars:
                    members = [by_bar[b].get(t) for t in tokens]
                    ok = all(m is not None and flag(m[group + "_valid"] if group in ("strict", "enriched", "microdev", "ofi", "oi") else "false") for m in members)
                    if group in ("strict", "enriched"):
                        ok = all(m is not None and flag(m[group + "_valid"]) for m in members)
                    if not ok:
                        vals.append(None)
                        continue
                    xs = [float(m[col]) for m in members]
                    vals.append(sum(xs) / len(xs) if metric == "microdev" else sum(xs))
                recomputed[name] = vals
                for i, b in enumerate(bars):
                    stats["basket_aggregates"].cmp(vals[i], series[name][i], tol, f"{date} bar {b} {name}")
    # ---- CE minus PE
    for key in baskets:
        for metric in RAW:
            ce, pe, cm = f"fixed_{key}_ce_{metric}", f"fixed_{key}_pe_{metric}", f"fixed_{key}_cemp_{metric}"
            if cm not in series:
                continue
            for i, b in enumerate(bars):
                exp = None if recomputed[ce][i] is None or recomputed[pe][i] is None else recomputed[ce][i] - recomputed[pe][i]
                stats["cemp"].cmp(exp, series[cm][i], tol, f"{date} bar {b} {cm}")
    # ---- windows for every series that has _mean3 / _sum3
    names = set(wide_rows[0].keys())
    for name in sorted(n for n in names):
        for kind in ("mean", "sum"):
            if f"{name}_{kind}3" not in names:
                continue
            base = recomputed.get(name, series[name])
            needs_known = name.startswith("fixed_")
            for k in WINDOWS:
                for i, b in enumerate(bars):
                    window = base[max(0, i - k + 1): i + 1]
                    ready = i >= k - 1 and all(v is not None for v in window) and (known[b] or not needs_known)
                    exp = (sum(window) / k if kind == "mean" else sum(window)) if ready else None
                    got = wide_by_bar[b][f"{name}_{kind}{k}"]
                    stats["windows"].cmp(exp, num(got), tol, f"{date} bar {b} {name}_{kind}{k}")
                    stats["window_ready_flags"].eq(flag(wide_by_bar[b][f"{name}_ready{k}"]) == ready, f"{date} bar {b} {name}_ready{k}")
                    cnt = sum(1 for v in window if v is not None)
                    stats["window_ready_flags"].eq(int(wide_by_bar[b][f"{name}_n{k}"]) == cnt, f"{date} bar {b} {name}_n{k}")
    # ---- plain diagnostics
    for name in names:
        m = re.match(r"^(.*)_strict_ratio_diag$", name)
        if m or name == "fut_strict_ratio_diag":
            prefix = m.group(1) + "_" if m else "fut_"
            buy = series.get(prefix + "strict_buy") or series.get("fut_strict_buy_vol")
            sell = series.get(prefix + "strict_sell") or series.get("fut_strict_sell_vol")
            if buy is None or sell is None:
                continue
            buy = recomputed.get(prefix + "strict_buy", buy)
            sell = recomputed.get(prefix + "strict_sell", sell)
            for i, b in enumerate(bars):
                exp = None if buy[i] is None or sell[i] is None or buy[i] + sell[i] == 0 else (buy[i] - sell[i]) / (buy[i] + sell[i])
                stats["ratio_diagnostics"].cmp(exp, series[name][i], tol, f"{date} bar {b} {name}")
    return {"date": date, "bars": len(bars), "baskets": {k: {s: len(t) for s, t in v.items()} for k, v in baskets.items()}, "stats": {k: v.as_dict() for k, v in stats.items()}}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--package", required=True)
    ap.add_argument("--zip")
    ap.add_argument("--tolerance", type=float, default=1e-9)
    a = ap.parse_args()
    days = sorted(d for d in os.listdir(a.package) if re.match(r"^\d{4}-\d{2}-\d{2}$", d) and os.path.exists(os.path.join(a.package, d, "fixed_contract_metrics_long.csv")))
    results = [validate_day(os.path.join(a.package, d), a.tolerance) for d in days]
    total_bad = sum(s["mismatches"] for r in results for s in r["stats"].values())
    total_n = sum(s["compared"] for r in results for s in r["stats"].values())
    max_diff = max((s["max_abs_difference"] for r in results for s in r["stats"].values()), default=0.0)
    report = {"tolerance_relative_and_absolute": a.tolerance, "days": len(results), "comparisons": total_n, "mismatches": total_bad, "max_abs_difference": max_diff, "passed": total_bad == 0, "per_day": results}
    out = os.path.join(a.package, "independent_validation_report.json")
    with open(out, "w", encoding="utf-8") as f:
        json.dump(report, f, indent=2)
    print(f"days {len(results)}, comparisons {total_n}, mismatches {total_bad}, max abs difference {max_diff:.3e}")
    for r in results:
        bad = {k: v["first_mismatch"] for k, v in r["stats"].items() if v["mismatches"]}
        if bad:
            print(r["date"], bad)
    if a.zip:
        sums = {}
        for root, _, files in os.walk(a.package):
            for fn in files:
                p = os.path.join(root, fn)
                rel = os.path.relpath(p, a.package).replace("\\", "/")
                if rel == "output_checksums_sha256.json":
                    continue
                h = hashlib.sha256()
                with open(p, "rb") as f:
                    for chunk in iter(lambda: f.read(1 << 20), b""):
                        h.update(chunk)
                sums[rel] = h.hexdigest()
        with open(os.path.join(a.package, "output_checksums_sha256.json"), "w", encoding="utf-8") as f:
            json.dump(dict(sorted(sums.items())), f, indent=2)
        with zipfile.ZipFile(a.zip, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as z:
            for root, _, files in os.walk(a.package):
                for fn in sorted(files):
                    p = os.path.join(root, fn)
                    z.write(p, os.path.relpath(p, a.package).replace("\\", "/"))
        print("zip written:", a.zip)
    return 0 if total_bad == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
