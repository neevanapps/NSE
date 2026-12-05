#!/usr/bin/env python
"""NiftyResearch - one cohesive, research-only utility for the NSE edge-discovery agent.

Capabilities: inspect-dataset, inspect-metrics, init-cycle, register, evaluate, report.
Reads ONLY the development partition under $NIFTY_RESEARCH_HOME/dev (see README.md for the isolation boundary).
Never connects to a database, never touches production code, strategy JSON or the VM. Output is deterministic.
"""
import argparse, ast, datetime as dt, hashlib, json, math, os, re, subprocess, sys
import warnings
import numpy as np
import pandas as pd

warnings.filterwarnings("ignore", category=pd.errors.PerformanceWarning)

DEFAULT_HOME = r"D:\Projects\Research-data\nifty_research_v1"
DATE_RE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
HID_RE = re.compile(r"^H-C\d{2}-\d{2,3}$")
ENTRY_FROM_MIN, ENTRY_TO_MIN = 570, 900  # 09:30 and 15:00 as minutes of the day
DEFAULT_BUDGET = {"max_hypotheses": 10, "max_total_tests": 100}
REQUIRED_FIELDS = ["hypothesis_id", "title", "economic_mechanism", "required_metrics", "feature_formula", "variants", "expected_sign",
                   "horizons", "primary_statistic", "baseline_and_controls", "success_criteria", "rejection_criteria", "permitted_partition"]
LIMITATIONS = [
    "Sibling and zero-duration bars of one source event share one availability instant; they are not independent observations and rate metrics are unavailable on zero-duration bars.",
    "Rolling windows of k bars are not wall-clock windows; one large tick can saturate a 10-bar window (see w*_dominated).",
    "Strong/Weak thresholds in dataset v2 come from prior dates only (calibration starts after 9 eligible prior dates); early development dates are 'uncalibrated'.",
    "An empty cell means unavailable, never zero. Missing values propagate through formulas.",
    "Option columns use per-bar selected strikes / the frozen 09:30 strike; they are not a continuous exact-contract price history and cannot price fills.",
    "LTP is not a trade marker for options (43-59% of option rows have LTP outside L1); quote fields are row-level with no per-field timestamps.",
    "Registry ids (fixed13650-summary-v1) and dataset-v2 column names are different catalogs; map by definition, not by name.",
]


class PartitionError(Exception):
    pass


class RegistrationError(Exception):
    pass


class CausalityError(Exception):
    pass


def home():
    return os.environ.get("NIFTY_RESEARCH_HOME", DEFAULT_HOME)


def _sha(b):
    return hashlib.sha256(b).hexdigest()


def _jload(p):
    with open(p, encoding="utf-8") as f:
        return json.load(f)


def _jdump(o, p, **kw):
    with open(p, "w", encoding="utf-8", newline="\n") as f:
        json.dump(o, f, **kw)


def _bytes(p):
    with open(p, "rb") as f:
        return f.read()


def _canon(o):
    return json.dumps(o, sort_keys=True, separators=(",", ":"), ensure_ascii=True)


def _rnd(o, nd=10):
    if isinstance(o, (float, np.floating)):
        o = float(o)
        return None if (math.isnan(o) or math.isinf(o)) else round(o, nd)
    if isinstance(o, np.integer):
        return int(o)
    if isinstance(o, np.bool_):
        return bool(o)
    if isinstance(o, dict):
        return {str(k): _rnd(v, nd) for k, v in o.items()}
    if isinstance(o, (list, tuple)):
        return [_rnd(v, nd) for v in o]
    return o


def tool_version():
    with open(os.path.abspath(__file__), "rb") as f:
        return _sha(f.read())[:16]


def code_ref():
    try:
        r = subprocess.run(["git", "rev-parse", "HEAD"], capture_output=True, text=True,
                           cwd=os.path.dirname(os.path.abspath(__file__)), timeout=10)
        return r.stdout.strip() or "n/a"
    except Exception:
        return "n/a"


# ----------------------------------------------------------------------------- partition-guarded dataset provider
class DevDataset:
    """Serves ONLY the development partition. Any other date is rejected and the attempt is logged."""

    def __init__(self, root=None):
        self.home = os.path.realpath(root or home())
        self.dev = os.path.join(self.home, "dev")
        mp = os.path.join(self.dev, "manifest_dev.json")
        if not os.path.isfile(mp):
            raise FileNotFoundError(f"development manifest not found: {mp}")
        self.manifest = _jload(mp)
        self.allowed = tuple(self.manifest["partitions"]["development"])
        self.meta = {r["date"]: r for r in self.manifest["dates"]}
        self.version = self.manifest.get("dataset_version", "unknown")
        self._cache = {}

    def _audit(self, msg):
        try:
            os.makedirs(os.path.join(self.home, "ledger"), exist_ok=True)
            with open(os.path.join(self.home, "ledger", "access_audit.log"), "a", encoding="utf-8") as f:
                f.write(f"{dt.datetime.now(dt.timezone.utc).isoformat(timespec='seconds')} {msg}\n")
        except OSError:
            pass

    def check(self, date):
        if not isinstance(date, str) or not DATE_RE.match(date):
            self._audit(f"REJECT malformed date {date!r}")
            raise PartitionError(f"malformed date {date!r}")
        if date not in self.allowed:
            self._audit(f"REJECT non-development date {date}")
            raise PartitionError(f"{date} is not in the approved Development partition; intermediate/forward/restricted data are not served")

    def _path(self, sub, name):
        p = os.path.realpath(os.path.join(self.dev, sub, name))
        if os.path.commonpath([p, os.path.realpath(self.dev)]) != os.path.realpath(self.dev):
            self._audit(f"REJECT path escape {p}")
            raise PartitionError("path escapes the development directory")
        return p

    def load(self, date):
        self.check(date)
        if date in self._cache:
            return self._cache[date].copy()
        bw = pd.read_csv(self._path("bars_wide", f"nifty_{date}_bars_wide.csv"), low_memory=False)
        ev = pd.read_csv(self._path("bar_event_meta", f"bar_event_meta_{date}.csv"))
        ev = ev.rename(columns={"seq": "bar_seq", "zero_duration": "ev_zero_duration"})
        df = bw.merge(ev, on="bar_seq", how="left", validate="one_to_one")
        if len(df) != len(bw):
            raise ValueError("event metadata join changed the bar count")
        df = df.sort_values("bar_seq").reset_index(drop=True).copy()
        df["end_ts"] = (pd.to_datetime(df["end_utc"], utc=True, format="ISO8601") - pd.Timestamp("1970-01-01", tz="UTC")).dt.total_seconds()
        df["tod_min"] = df["end_ist"].str[11:13].astype(int) * 60 + df["end_ist"].str[14:16].astype(int)
        m = self.meta[date]["instruments"]
        df["dte_cal"] = (dt.date.fromisoformat(m["weekly_option_expiry"]) - dt.date.fromisoformat(date)).days
        self._cache[date] = df
        return df.copy()

    def verify_checksums(self):
        sums = os.path.join(self.home, "SHA256SUMS.txt")
        bad, n = [], 0
        if not os.path.isfile(sums):
            return {"checked": 0, "bad": ["SHA256SUMS.txt missing"]}
        for line in _bytes(sums).decode("utf-8").splitlines():
            h, rel = line.split("  ", 1)
            if not rel.replace("\\", "/").startswith("dev/"):
                continue
            p = os.path.join(self.home, rel)
            n += 1
            if not os.path.isfile(p) or _sha(_bytes(p)) != h:
                bad.append(rel)
        return {"checked": n, "bad": bad}


# ----------------------------------------------------------------------------- feature DSL (causal by construction)
def _ez(x, minn=20):
    mu = x.expanding(int(minn)).mean()
    sd = x.expanding(int(minn)).std(ddof=0)
    return (x - mu) / sd.where(sd > 0)


def _where(c, a, b):
    return pd.Series(np.where(c.isna(), np.nan, np.where(c > 0, a, b)), index=c.index)


FUNCS = {
    "lag": lambda x, k: x.shift(int(k)),
    "diff": lambda x, k=1: x.diff(int(k)),
    "rsum": lambda x, w: x.rolling(int(w), min_periods=int(w)).sum(),
    "rmean": lambda x, w: x.rolling(int(w), min_periods=int(w)).mean(),
    "rstd": lambda x, w: x.rolling(int(w), min_periods=int(w)).std(ddof=0),
    "cumsum": lambda x: x.cumsum(skipna=False),
    "ewm": lambda x, span: x.ewm(span=int(span), adjust=False, min_periods=int(span)).mean(),
    "ez": _ez,
    "sign": lambda x: np.sign(x),
    "absf": lambda x: x.abs(),
    "clip": lambda x, lo, hi: x.clip(lo, hi),
    "ratio": lambda a, b: a / b.where(b != 0),
    "where": _where,
}
ARGLIM = {"lag": (1, 400), "diff": (1, 400), "rsum": (2, 400), "rmean": (2, 400), "rstd": (2, 400), "ewm": (2, 400), "ez": (5, 400)}
_BINOPS = {ast.Add: lambda a, b: a + b, ast.Sub: lambda a, b: a - b, ast.Mult: lambda a, b: a * b,
           ast.Div: lambda a, b: (a / b.where(b != 0)) if isinstance(b, pd.Series) else a / b}


def _cmp(op, a, b):
    bs = b if isinstance(b, pd.Series) else pd.Series(b, index=a.index)
    r = (a > bs) if op is ast.Gt else (a < bs)
    return r.astype(float).where(~(a.isna() | bs.isna()))


def parse_formula(expr, columns):
    if len(expr) > 600:
        raise RegistrationError("formula too long")
    try:
        tree = ast.parse(expr, mode="eval")
    except SyntaxError as e:
        raise RegistrationError(f"formula syntax error: {e}")
    n, used = 0, set()
    for node in ast.walk(tree):
        n += 1
        if n > 120:
            raise RegistrationError("formula too complex")
        if isinstance(node, ast.Name):
            if node.id in FUNCS:
                continue
            if node.id.startswith("_") or node.id not in columns:
                raise RegistrationError(f"unknown column or name {node.id!r}")
            used.add(node.id)
        elif isinstance(node, ast.Call):
            if not isinstance(node.func, ast.Name) or node.func.id not in FUNCS or node.keywords:
                raise RegistrationError("only whitelisted functions with positional arguments are allowed")
            fn = node.func.id
            if fn in ARGLIM and len(node.args) > 1:
                a = node.args[1]
                if not (isinstance(a, ast.Constant) and isinstance(a.value, (int, float))):
                    raise RegistrationError(f"{fn} window must be a numeric constant")
                lo, hi = ARGLIM[fn]
                if not (lo <= a.value <= hi):
                    raise RegistrationError(f"{fn} argument {a.value} outside [{lo},{hi}] (causal look-back only)")
        elif isinstance(node, (ast.Attribute, ast.Subscript, ast.Lambda, ast.Dict, ast.List, ast.Tuple, ast.Starred,
                               ast.IfExp, ast.ListComp, ast.GeneratorExp, ast.Await, ast.Pow, ast.Mod, ast.FloorDiv)):
            raise RegistrationError(f"disallowed syntax {type(node).__name__}")
    return tree, sorted(used)


def eval_formula(tree, df):
    def ev(n):
        if isinstance(n, ast.Expression):
            return ev(n.body)
        if isinstance(n, ast.Constant):
            return float(n.value)
        if isinstance(n, ast.Name):
            return pd.to_numeric(df[n.id], errors="coerce").astype(float)
        if isinstance(n, ast.UnaryOp) and isinstance(n.op, ast.USub):
            return -ev(n.operand)
        if isinstance(n, ast.UnaryOp) and isinstance(n.op, ast.UAdd):
            return ev(n.operand)
        if isinstance(n, ast.BinOp) and type(n.op) in _BINOPS:
            return _BINOPS[type(n.op)](ev(n.left), ev(n.right))
        if isinstance(n, ast.Compare) and len(n.ops) == 1 and type(n.ops[0]) in (ast.Gt, ast.Lt):
            a, b = ev(n.left), ev(n.comparators[0])
            a = a if isinstance(a, pd.Series) else pd.Series(a, index=df.index)
            return _cmp(type(n.ops[0]), a, b)
        if isinstance(n, ast.Call):
            return FUNCS[n.func.id](*[ev(a) for a in n.args])
        raise RegistrationError(f"unsupported node {type(n).__name__}")
    r = ev(tree)
    if not isinstance(r, pd.Series):
        r = pd.Series(float(r), index=df.index)
    return r.replace([np.inf, -np.inf], np.nan)


def causality_check(tree, df, seed):
    """Truncation test: values before the cut must not change when later bars are removed."""
    full = eval_formula(tree, df)
    rng = np.random.default_rng(seed)
    cuts = {int(len(df) * f) for f in (0.3, 0.6, 0.9)} | {int(rng.integers(30, max(31, len(df))))}
    for c in sorted(cuts):
        if c < 20 or c >= len(df):
            continue
        part = eval_formula(tree, df.iloc[:c].copy())
        if not np.allclose(full.iloc[:c].to_numpy(), part.to_numpy(), equal_nan=True, rtol=1e-9, atol=1e-9):
            raise CausalityError(f"feature changes when future bars are removed (cut {c})")
    return True


# ----------------------------------------------------------------------------- labels and statistics
def forward_labels(df, bars=None, seconds=None):
    """y = close(end bar) - open(next bar). Reference = the NEXT bar's open (first price after the decision instant).
    bars: end bar is i+bars. seconds: end bar is the last bar completed within end_i + seconds.
    Labels are used ONLY as the dependent variable, never as an input to features."""
    n = len(df)
    op = df["fut_open"].to_numpy(float)
    cl = df["fut_close"].to_numpy(float)
    t = df["end_ts"].to_numpy(float)
    y = np.full(n, np.nan)
    el = np.full(n, np.nan)
    for i in range(n - 1):
        j = i + bars if bars is not None else int(np.searchsorted(t, t[i] + seconds, side="right") - 1)
        if j <= i or j >= n:
            continue
        y[i] = cl[j] - op[i + 1]
        el[i] = t[j] - t[i]
    return y, el


def label_paths(df, bars=None, seconds=None, delay_s=None, delay_bars=None):
    """Unified label + path builder (used by evaluation of delayed horizons and by diagnostics).
    Nominal (no delay): entry = open of the NEXT bar, path = bars i+1..j  (identical to forward_labels).
    Delayed: entry = CLOSE of bar r, the first bar whose end instant is >= decision end + delay (delay_s) or r = i+delay_bars.
    That close is a real observed futures print; nothing is interpolated. Bar granularity means the achieved delay is
    t_end(r) - t_end(i) >= the requested delay (reported). Sub-bar delays cannot be resolved below the next bar's duration."""
    n = len(df)
    op, cl = df["fut_open"].to_numpy(float), df["fut_close"].to_numpy(float)
    t = df["end_ts"].to_numpy(float)
    y, el, dly = (np.full(n, np.nan) for _ in range(3))
    ent = np.full(n, np.nan)
    first, last = (np.full(n, -1, dtype=int) for _ in range(2))
    delayed = delay_s is not None or delay_bars is not None
    for i in range(n - 1):
        if not delayed:
            r, e, p0 = i, op[i + 1], i + 1
            j = i + bars if bars is not None else int(np.searchsorted(t, t[i] + seconds, side="right") - 1)
        else:
            r = i + int(delay_bars) if delay_bars is not None else int(np.searchsorted(t, t[i] + float(delay_s), side="left"))
            if r <= i or r >= n:
                continue
            e, p0 = cl[r], r + 1
            j = r + bars if bars is not None else int(np.searchsorted(t, t[r] + seconds, side="right") - 1)
        if j < p0 or j >= n or (delayed and j <= r):
            continue
        y[i], ent[i], first[i], last[i] = cl[j] - e, e, p0, j
        el[i] = t[j] - t[i]
        dly[i] = (t[r] - t[i]) if delayed else 0.0
    return {"y": y, "elapsed": el, "delay": dly, "entry": ent, "first": first, "last": last}


def horizon_labels(df, h):
    lp = label_paths(df, h.get("bars"), h.get("seconds"), h.get("delay_s"), h.get("delay_bars"))
    return lp


def hkey(h):
    k = ("b%d" % h["bars"]) if "bars" in h else ("s%d" % h["seconds"])
    if "delay_s" in h:
        k += "|ds%g" % h["delay_s"]
    if "delay_bars" in h:
        k += "|db%d" % h["delay_bars"]
    return k


def session_stat(stat, f, y, mask):
    ok = mask & np.isfinite(f) & np.isfinite(y)
    k = int(ok.sum())
    if k < 30:
        return float("nan"), k
    if stat == "ic_r0":
        z, yy = f[ok], y[ok]
        d = math.sqrt(float(np.sum(z * z)) * float(np.sum(yy * yy)))
        return (float(np.sum(z * yy) / d) if d > 0 else float("nan")), k
    s = np.sign(f[ok])
    nz = s != 0
    if nz.sum() < 30:
        return float("nan"), int(nz.sum())
    yb = float(np.nanmean(y[mask & np.isfinite(y)]))
    return float(np.mean(s[nz] * (y[ok][nz] - yb))), int(nz.sum())


def signflip_p(v, seed):
    v = np.asarray(v, float)
    n = len(v)
    obs = abs(v.mean())
    if n <= 16:
        bits = ((np.arange(2 ** n)[:, None] >> np.arange(n)) & 1) * 2 - 1
        m = np.abs(bits @ v / n)
    else:
        rng = np.random.default_rng(seed)
        m = np.abs((rng.integers(0, 2, (100000, n)) * 2 - 1) @ v / n)
    return float((m >= obs - 1e-12).mean())


def boot_ci(v, seed, level=0.95, B=5000):
    v = np.asarray(v, float)
    rng = np.random.default_rng(seed)
    means = v[rng.integers(0, len(v), (B, len(v)))].mean(1)
    a = (1 - level) / 2 * 100
    return [float(np.percentile(means, a)), float(np.percentile(means, 100 - a))]


def bh_adjust(ps):
    ps = np.asarray(ps, float)
    m = len(ps)
    order = np.argsort(ps)
    adj = np.empty(m)
    run = 1.0
    for rank, idx in reversed(list(enumerate(order, 1))):
        run = min(run, ps[idx] * m / rank)
        adj[idx] = run
    return adj.tolist()


def _summ(vals, expected_sign, seed, level):
    v = np.array([x for x in vals if np.isfinite(x)], float) * expected_sign
    if len(v) < 3:
        return {"n_sessions": int(len(v)), "mean_adj": None}
    sd = float(v.std(ddof=1))
    mean = float(v.mean())
    return {"n_sessions": int(len(v)), "mean_adj": mean, "sd": sd, "t": mean / (sd / math.sqrt(len(v))) if sd > 0 else None,
            "p_signflip": signflip_p(v, seed), "ci": boot_ci(v, seed, level), "sessions_same_sign": int((v > 0).sum())}


def base_mask(df):
    ok = df["flag_bar_valid"].astype(str).str.lower().isin(["true", "1"]).to_numpy() if "flag_bar_valid" in df.columns else np.ones(len(df), bool)
    t = df["tod_min"].to_numpy()
    return (t >= ENTRY_FROM_MIN) & (t < ENTRY_TO_MIN) & ok


def sens_masks(df, base):
    nd = ~((df["ev_zero_duration"].fillna(0).to_numpy() == 1) | (df["w10_dominated"].fillna(0).to_numpy() == 1))
    last = df["sibling_ordinal"].to_numpy() == df["sibling_count"].to_numpy() - 1
    return {"all_bars": base, "excl_event_dominated": base & nd, "collapsed_to_events": base & last}


# ----------------------------------------------------------------------------- ledger
def ledger_name():
    """Ledger directory (relative to the dataset home). Default 'ledger' (cycle C01); later cycles use their own directory."""
    n = os.environ.get("NIFTY_RESEARCH_LEDGER", "ledger")
    if not re.match(r"^ledger[A-Za-z0-9_]*$", n):
        raise RegistrationError("NIFTY_RESEARCH_LEDGER must look like 'ledger' or 'ledger_c02'")
    return n


def led(path):
    return os.path.join(home(), ledger_name(), path)


def prior_evaluations():
    """Completed primary tests of earlier cycles, so that BH covers the cumulative search (C01 + C02 + ...)."""
    out = []
    for name in cycle().get("prior_ledgers", []):
        p = os.path.join(home(), name, "evaluations.jsonl")
        out += [(e["hid"], t["id"], t["p"]) for e in _read_jsonl(p) if e["status"] == "COMPLETED" for t in e["primary_tests"]]
    return out


def _read_jsonl(p):
    if not os.path.isfile(p):
        return []
    with open(p, encoding="utf-8") as f:
        return [json.loads(line) for line in f if line.strip()]


def _append_jsonl(p, rec):
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, "a", encoding="utf-8", newline="\n") as f:
        f.write(json.dumps(rec, sort_keys=True) + "\n")


def cycle():
    p = led("cycle.json")
    if not os.path.isfile(p):
        raise RegistrationError("no cycle initialised: run init-cycle first")
    return _jload(p)


def init_cycle(cycle_id, budget=None, prior=None):
    p = led("cycle.json")
    if os.path.isfile(p):
        raise RegistrationError("a cycle already exists; archive the ledger directory before starting another")
    b = dict(DEFAULT_BUDGET)
    b.update(budget or {})
    os.makedirs(os.path.dirname(p), exist_ok=True)
    rec = {"cycle_id": cycle_id, "budget": b, "created_utc": dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds"), "partition": "development"}
    if prior:
        pr = {}
        for name in prior:
            d = os.path.join(home(), name)
            if name == ledger_name() or not os.path.isfile(os.path.join(d, "cycle.json")):
                raise RegistrationError(f"prior ledger {name!r} not found")
            pr[name] = {f: _sha(_bytes(os.path.join(d, f))) for f in ("hypotheses.jsonl", "evaluations.jsonl") if os.path.isfile(os.path.join(d, f))}
        rec["prior_ledgers"] = sorted(pr)
        rec["prior_ledger_hashes_at_creation"] = pr
    _jdump(rec, p, indent=1)
    return rec


def n_tests(spec):
    return len(spec["variants"]) * len(spec["horizons"])


def _expr(spec, v):
    return spec["feature_formula"].format(**{k: x for k, x in v.items() if k != "name"})


def register(spec, ds):
    cyc = cycle()
    regs = _read_jsonl(led("hypotheses.jsonl"))
    for fld in REQUIRED_FIELDS:
        if fld not in spec or spec[fld] in (None, "", [], {}):
            raise RegistrationError(f"missing required field {fld!r}")
    if not HID_RE.match(spec["hypothesis_id"]):
        raise RegistrationError("hypothesis_id must look like H-C01-01")
    if any(r["spec"]["hypothesis_id"] == spec["hypothesis_id"] for r in regs):
        raise RegistrationError("hypothesis id already registered; a change is a new hypothesis")
    if spec["permitted_partition"] != "development":
        raise RegistrationError("only the development partition is permitted under this approval")
    if spec["expected_sign"] not in (-1, 1):
        raise RegistrationError("expected_sign must be +1 or -1")
    if spec["primary_statistic"] not in ("ic_r0", "signed_move_excess"):
        raise RegistrationError("primary_statistic must be ic_r0 or signed_move_excess")
    if len(regs) + 1 > cyc["budget"]["max_hypotheses"]:
        raise RegistrationError("hypothesis budget exhausted")
    used = sum(n_tests(r["spec"]) for r in regs)
    if used + n_tests(spec) > cyc["budget"]["max_total_tests"]:
        raise RegistrationError(f"test budget exceeded ({used}+{n_tests(spec)} > {cyc['budget']['max_total_tests']})")
    if not all(isinstance(h, dict) and (("bars" in h) != ("seconds" in h)) for h in spec["horizons"]):
        raise RegistrationError("each horizon needs exactly one of bars/seconds")
    if not all(h.get("bars", 1) >= 1 and h.get("seconds", 1) >= 1 for h in spec["horizons"]):
        raise RegistrationError("horizons must be positive")
    for h in spec["horizons"]:
        if set(h) - {"bars", "seconds", "delay_s", "delay_bars"}:
            raise RegistrationError(f"unknown horizon keys {sorted(set(h) - {'bars', 'seconds', 'delay_s', 'delay_bars'})}")
        if "delay_s" in h and "delay_bars" in h:
            raise RegistrationError("use delay_s or delay_bars, not both")
        if h.get("delay_s", 1) <= 0 or h.get("delay_bars", 1) < 1 or int(h.get("delay_bars", 1)) != h.get("delay_bars", 1):
            raise RegistrationError("delay_s must be > 0 and delay_bars a positive integer")
    sc = spec["success_criteria"]
    for k in ("min_sessions_same_sign", "ci_level", "fdr_q"):
        if k not in sc:
            raise RegistrationError(f"success_criteria.{k} is required (declared before evaluation)")
    sample = ds.load(ds.allowed[0])
    cols = set(sample.columns)
    for m in spec["required_metrics"]:
        if m not in cols:
            raise RegistrationError(f"required metric/column {m!r} not in the dataset")
    seed = int(_sha(spec["hypothesis_id"].encode())[:6], 16)
    for v in spec["variants"]:
        if not isinstance(v, dict) or "name" not in v:
            raise RegistrationError("each variant needs a name")
        try:
            expr = _expr(spec, v)
        except (KeyError, IndexError) as e:
            raise RegistrationError(f"variant {v.get('name')}: unfilled placeholder {e}")
        tree, used_cols = parse_formula(expr, cols)
        extra = set(used_cols) - set(spec["required_metrics"])
        if extra:
            raise RegistrationError(f"formula uses columns not declared in required_metrics: {sorted(extra)}")
        causality_check(tree, sample, seed)
    prev = regs[-1]["reg_hash"] if regs else "GENESIS"
    body = {"spec": spec, "dataset_version": ds.version, "tool_version": tool_version(), "code_ref": code_ref(), "prev_hash": prev,
            "search_budget_accounting": {"tests_this_hypothesis": n_tests(spec), "tests_used_before": used,
                                         "tests_budget": cyc["budget"]["max_total_tests"], "hypotheses_budget": cyc["budget"]["max_hypotheses"]}}
    rec = dict(body, reg_hash=_sha(_canon(body).encode()), seq=len(regs) + 1,
               registered_utc=dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds"))
    _append_jsonl(led("hypotheses.jsonl"), rec)
    return rec


def evaluate(hid, ds, reproduce=False):
    regs = _read_jsonl(led("hypotheses.jsonl"))
    r = next((x for x in regs if x["spec"]["hypothesis_id"] == hid), None)
    if r is None:
        raise RegistrationError(f"{hid} is not registered; evaluation refused")
    body = {k: r[k] for k in ("spec", "dataset_version", "tool_version", "code_ref", "prev_hash", "search_budget_accounting")}
    if _sha(_canon(body).encode()) != r["reg_hash"]:
        raise RegistrationError("registered specification was altered (hash mismatch)")
    if r["dataset_version"] != ds.version:
        raise RegistrationError("dataset version differs from the registered one")
    evals = _read_jsonl(led("evaluations.jsonl"))
    prior = [e for e in evals if e["hid"] == hid and e["status"] == "COMPLETED"]
    if prior and not reproduce:
        raise RegistrationError("already evaluated; use --reproduce to re-run for verification (no new search budget)")
    if reproduce and not prior:
        raise RegistrationError("nothing to reproduce yet")
    spec = r["spec"]
    seed = int(r["reg_hash"][:8], 16)
    started = dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds")
    try:
        out = _run(spec, ds, seed)
    except Exception as e:
        if not reproduce:
            _append_jsonl(led("evaluations.jsonl"), {"seq": len(evals) + 1, "hid": hid, "reg_hash": r["reg_hash"], "status": "ERROR",
                                                      "error": f"{type(e).__name__}: {e}", "started_utc": started, "tests_run": 0})
        raise
    out["reg_hash"] = r["reg_hash"]
    out["dataset_version"] = ds.version
    out = _rnd(out)
    h = _sha(_canon(out).encode())  # hash of the deterministic computation, before ledger-dependent verdict annotations
    if reproduce:
        return {"reproduced": h == prior[-1]["output_hash"], "output_hash": h, "stored_hash": prior[-1]["output_hash"]}
    allp = [(e["hid"], t["id"], t["p"]) for e in evals if e["status"] == "COMPLETED" for t in e["primary_tests"]] + [(hid, t["id"], t["p"]) for t in out["primary_tests"]] + prior_evaluations()
    adj = bh_adjust([p for _, _, p in allp])
    mine = {tid: a for (hh, tid, _), a in zip(allp, adj) if hh == hid}
    sc = spec["success_criteria"]
    for t in out["primary_tests"]:
        t["bh_adj_provisional"] = mine[t["id"]]
        t["verdict"] = "SURVIVES_PREDICTION_SCREEN" if (t["criteria"] and all(t["criteria"].values()) and t["bh_adj_provisional"] <= sc["fdr_q"]) else "REJECTED"
    annotated = _sha(_canon(out).encode())
    os.makedirs(led("results"), exist_ok=True)
    _jdump(out, led(f"results/{hid}_{r['reg_hash'][:8]}.json"), indent=1, sort_keys=True)
    _append_jsonl(led("evaluations.jsonl"), {"seq": len(evals) + 1, "hid": hid, "reg_hash": r["reg_hash"], "status": "COMPLETED", "output_hash": h, "annotated_hash": annotated,
                                              "started_utc": started, "tests_run": n_tests(spec),
                                              "primary_tests": [{"id": t["id"], "p": t["p"], "verdict": t["verdict"]} for t in out["primary_tests"]]})
    return {"output_hash": h, "tests": [{"id": t["id"], "mean_adj": t["summary"].get("mean_adj"), "p": t["p"],
                                          "bh_adj_provisional": t["bh_adj_provisional"], "verdict": t["verdict"]} for t in out["primary_tests"]]}


def _std(stat):
    return (lambda x: _ez(pd.Series(x)).to_numpy(float)) if stat == "ic_r0" else (lambda x: x)


def _cell(spec, v, h, key, sessions, bases, feats, std, labeler, seed):
    stat, es, sc = spec["primary_statistic"], spec["expected_sign"], spec["success_criteria"]
    level = sc["ci_level"]
    dl = list(sessions)
    dly_present = bool(h.get("delay_s") is not None or h.get("delay_bars") is not None or h.get("_tick"))
    per = {k: {} for k in ("all_bars", "excl_event_dominated", "collapsed_to_events")}
    ctl = {k: {} for k in ("placebo_shift", "placebo_cross_session", "tod_matched")}
    elapsed, miss, events, pooled, labels, achieved = [], {}, 0, 0, {}, []
    for d, df in sessions.items():
        y, el, dly = labeler(d, df)
        achieved += [x for x in dly[np.isfinite(y)]] if dly is not None else []
        labels[d] = y
        elapsed += [x for x in el if np.isfinite(x)]
        base = bases[d]
        f = feats[d]
        miss[d] = float(np.mean(~np.isfinite(f[base]))) if base.any() else None
        for name, mk in sens_masks(df, base).items():
            sf = std(f)
            s, k = session_stat(stat, sf, y, mk)
            per[name][d] = s
            if name == "all_bars":
                pooled += k
                events += int(df.loc[mk & np.isfinite(sf) & np.isfinite(y), "event_id"].nunique())
        sh = max(60, len(df) // 3)
        ctl["placebo_shift"][d] = session_stat(stat, std(f), np.roll(y, sh), base)[0]
    for i, d in enumerate(dl):
        df = sessions[d]
        fo = feats[dl[(i + 1) % len(dl)]]
        fx = np.full(len(df), np.nan)
        m = min(len(fo), len(df))
        fx[:m] = fo[:m]
        ctl["placebo_cross_session"][d] = session_stat(stat, std(fx), labels[d], bases[d])[0]
    for d in dl:
        bucket = sessions[d]["tod_min"].to_numpy() // 30
        pool = {}
        for b in np.unique(bucket):
            vals = np.concatenate([labels[o][(sessions[o]["tod_min"].to_numpy() // 30) == b] for o in dl if o != d])
            vals = vals[np.isfinite(vals)]
            pool[b] = float(vals.mean()) if len(vals) else np.nan
        yb = labels[d] - np.array([pool[b] for b in bucket])
        ctl["tod_matched"][d] = session_stat(stat, std(feats[d]), yb, bases[d])[0]
    summ = {k: _summ(list(x.values()), es, seed, level) for k, x in per.items()}
    plc = {k: _summ(list(x.values()), es, seed, level) for k, x in ctl.items()}
    prim = summ["all_bars"]
    dte = {}
    for d in dl:
        dte.setdefault(int(min(sessions[d]["dte_cal"].iloc[0], 2)), []).append(per["all_bars"][d])
    dte_s = {f"dte_{k}{'+' if k == 2 else ''}": {"n_sessions": int(np.isfinite(vv).sum()),
                                                 "mean_adj": float(np.nanmean(np.array(vv) * es)) if np.isfinite(vv).any() else None} for k, vv in sorted(dte.items())}
    crit = {}
    if prim.get("mean_adj") is not None:
        crit["effect_in_expected_direction"] = prim["mean_adj"] > 0
        crit["sessions_same_sign"] = prim["sessions_same_sign"] >= sc["min_sessions_same_sign"]
        crit["ci_excludes_zero"] = prim["ci"][0] > 0
        crit["beats_placebo"] = all((plc[k].get("mean_adj") is None) or (abs(plc[k]["mean_adj"]) < prim["mean_adj"]) for k in ("placebo_shift", "placebo_cross_session"))
        crit["robust_to_event_dominance"] = all((summ[k].get("mean_adj") or 0) > 0 for k in ("excl_event_dominated", "collapsed_to_events"))
        crit["tod_matched_same_sign"] = (plc["tod_matched"].get("mean_adj") or 0) > 0
    return {
        "id": key, "variant": v, "horizon": h, "summary": prim, "p": prim["p_signflip"] if prim.get("p_signflip") is not None else 1.0, "criteria": crit,
        "per_session_stat": per["all_bars"], "sensitivity": summ, "negative_controls_and_baselines": plc, "dte_conditioned": dte_s,
        "feature_missingness_by_session": miss,
        "elapsed_seconds": {"n": len(elapsed), "p10": float(np.percentile(elapsed, 10)) if elapsed else None,
                            "median": float(np.median(elapsed)) if elapsed else None, "p90": float(np.percentile(elapsed, 90)) if elapsed else None},
        "pooled_bars_not_independent": pooled, "independent_source_events": events,
        **({"achieved_delay_seconds": {"n": len(achieved), "p10": float(np.percentile(achieved, 10)) if achieved else None,
                                       "median": float(np.median(achieved)) if achieved else None,
                                       "p90": float(np.percentile(achieved, 90)) if achieved else None}} if dly_present else {})}


def _run(spec, ds, seed):
    cols = set(ds.load(ds.allowed[0]).columns)
    stat, es, sc = spec["primary_statistic"], spec["expected_sign"], spec["success_criteria"]
    level = sc["ci_level"]
    dl = list(ds.allowed)
    sessions = {d: ds.load(d) for d in dl}
    std = _std(stat)
    res = {"hypothesis_id": spec["hypothesis_id"], "primary_statistic": stat, "sessions": dl, "primary_tests": [], "notes": [
        "pooled bar counts are NOT independent observations; the session is the unit of evidence",
        "BH adjustment is provisional and recomputed over the whole ledger by 'report'"]}
    bases = {d: base_mask(df) for d, df in sessions.items()}
    for v in spec["variants"]:
        tree, _ = parse_formula(_expr(spec, v), cols)
        feats = {d: eval_formula(tree, df).to_numpy(float) for d, df in sessions.items()}
        for df in sessions.values():
            causality_check(tree, df, seed)
        for h in spec["horizons"]:
            key = f"{v['name']}|{hkey(h)}"
            delayed = "delay_s" in h or "delay_bars" in h
            def labeler(d, df, h=h, delayed=delayed):
                if delayed:
                    lp = label_paths(df, h.get("bars"), h.get("seconds"), h.get("delay_s"), h.get("delay_bars"))
                    return lp["y"], lp["elapsed"], lp["delay"]
                y, el = forward_labels(df, h.get("bars"), h.get("seconds"))
                return y, el, None
            res["primary_tests"].append(_cell(spec, v, h, key, sessions, bases, feats, std, labeler, seed))
    return res


def render_report():
    regs = _read_jsonl(led("hypotheses.jsonl"))
    evals = _read_jsonl(led("evaluations.jsonl"))
    cyc = cycle()
    allt = [(e["hid"], t) for e in evals if e["status"] == "COMPLETED" for t in e["primary_tests"]]
    prior = prior_evaluations()
    adj_all = bh_adjust([t["p"] for _, t in allt] + [p for _, _, p in prior]) if (allt or prior) else []
    adj = adj_all[:len(allt)]
    L = [f"# Research cycle {cyc['cycle_id']} - partition: development only", "",
         f"Registered hypotheses: {len(regs)} / {cyc['budget']['max_hypotheses']}; declared tests: {sum(n_tests(r['spec']) for r in regs)} / {cyc['budget']['max_total_tests']}; evaluated tests: {len(allt)}", "",
         f"Cumulative search burden: {len(allt)} tests this cycle + {len(prior)} from prior cycles {cyc.get('prior_ledgers', [])} = {len(allt) + len(prior)}; BH is computed over all of them.", "",
         "Every registered hypothesis is listed, including failures. NO EDGE ESTABLISHED is a valid result.", "",
         "| hypothesis | status | tests | surviving screen (BH over ledger) |", "|---|---|---|---|"]
    surv_any = False
    for r in regs:
        h = r["spec"]["hypothesis_id"]
        ev = [e for e in evals if e["hid"] == h]
        st = ev[-1]["status"] if ev else "REGISTERED_NOT_EVALUATED"
        mine = [(t, a) for (hh, t), a in zip(allt, adj) if hh == h]
        surv = sum(1 for t, a in mine if t["verdict"].startswith("SURVIVES") and a <= r["spec"]["success_criteria"]["fdr_q"])
        surv_any = surv_any or surv > 0
        L.append(f"| {h} {r['spec']['title']} | {st} | {n_tests(r['spec'])} | {surv} |")
    L += ["", "Decision label for this cycle: " + ("RESEARCH_CANDIDATE review needed (a screen was survived; not an edge claim)" if surv_any else "NO EDGE ESTABLISHED (no test survived the registered screen)")]
    return "\n".join(L)


# ----------------------------------------------------------------------------- descriptive diagnostics (no new search budget)
DECAY_BARS = [1, 2, 3, 5, 8, 13, 20]
DECAY_SECONDS = [30, 60, 120, 300, 600]
DELAY_SECONDS = [1, 5, 15, 30, 60, 120]
DELAY_BARS = [1, 2, 3]


def _directional_stats(df, f_std, lp, base, es):
    """Hit rate and favourable/adverse excursions for the bars that carry a (non-zero) directional prediction.
    Direction d = expected_sign * sign(standardised feature). Excursions use the bars of the label path only
    (high/low after the entry price), so they never include information from before the entry."""
    y = lp["y"]
    d = np.sign(f_std) * es
    ok = base & np.isfinite(f_std) & np.isfinite(y) & (d != 0)
    idx = np.where(ok)[0]
    if len(idx) < 30:
        return None
    hi, lo = df["fut_high"].to_numpy(float), df["fut_low"].to_numpy(float)
    mfe, mae, mfe_u, mae_u = [], [], [], []
    for i in idx:
        a, b, e = lp["first"][i], lp["last"][i], lp["entry"][i]
        up = np.nanmax(hi[a:b + 1]) - e
        dn = e - np.nanmin(lo[a:b + 1])
        if d[i] > 0:
            mfe.append(up), mae.append(dn)
        else:
            mfe.append(dn), mae.append(up)
        mfe_u.append((up + dn) / 2), mae_u.append((up + dn) / 2)
    yy, dd = y[idx], d[idx]
    nz = yy != 0
    hit = float(np.mean(np.sign(yy[nz]) == dd[nz]))
    pu, pd_ = float(np.mean(yy[nz] > 0)), float(np.mean(dd[nz] > 0))
    exp_hit = pd_ * pu + (1 - pd_) * (1 - pu)
    mfe, mae, mfe_u = np.array(mfe), np.array(mae), np.array(mfe_u)
    return {"n_active": int(len(idx)), "hit_rate": hit, "hit_expected_if_independent": exp_hit, "hit_excess": hit - exp_hit,
            "mean_directed_move": float(np.mean(dd * yy)), "mfe_mean": float(mfe.mean()), "mae_mean": float(mae.mean()),
            "mfe_minus_mae": float((mfe - mae).mean()), "mfe_over_mae": float(mfe.mean() / mae.mean()) if mae.mean() > 0 else None,
            "undirected_excursion_mean": float(mfe_u.mean()), "mfe_excess_vs_undirected": float((mfe - mfe_u).mean()),
            "mae_excess_vs_undirected": float((mae - mfe_u).mean())}


def diagnose(hid, ds):
    regs = _read_jsonl(led("hypotheses.jsonl"))
    r = next((x for x in regs if x["spec"]["hypothesis_id"] == hid), None)
    if r is None or not any(e["hid"] == hid and e["status"] == "COMPLETED" for e in _read_jsonl(led("evaluations.jsonl"))):
        raise RegistrationError(f"{hid} must be registered AND evaluated before diagnostics are produced (diagnostics are descriptive and add no search budget)")
    spec = r["spec"]
    cols = set(ds.load(ds.allowed[0]).columns)
    stat, es, sc = spec["primary_statistic"], spec["expected_sign"], spec["success_criteria"]
    seed = int(r["reg_hash"][:8], 16)
    std = _std(stat)
    dl = list(ds.allowed)
    sessions = {d: ds.load(d) for d in dl}
    bases = {d: base_mask(df) for d, df in sessions.items()}
    out = {"hypothesis_id": hid, "reg_hash": r["reg_hash"], "kind": "DESCRIPTIVE_DIAGNOSTICS_NOT_A_NEW_TEST", "sessions": dl, "variants": {}}
    for v in spec["variants"]:
        tree, _ = parse_formula(_expr(spec, v), cols)
        sf = {d: std(eval_formula(tree, df).to_numpy(float)) for d, df in sessions.items()}
        vo = {"per_horizon": {}, "decay_vs_horizon": {}, "decay_vs_delay": {}}
        for h in spec["horizons"]:
            per = {}
            for d, df in sessions.items():
                lp = horizon_labels(df, h)
                per[d] = _directional_stats(df, sf[d], lp, bases[d], es)
                per[d] = per[d] and dict(per[d], stat=session_stat(stat, sf[d], lp["y"], bases[d])[0] * es)
            agg = {}
            for k in ("hit_excess", "hit_rate", "mfe_excess_vs_undirected", "mae_excess_vs_undirected", "mfe_minus_mae", "mean_directed_move", "stat"):
                vals = [x[k] for x in per.values() if x]
                agg[k] = _summ(vals, 1, seed, sc["ci_level"]) if len(vals) >= 3 else None
                if agg[k]:
                    agg[k].pop("t", None)
            vo["per_horizon"][hkey(h)] = {"aggregate_over_sessions": agg, "per_session": per}
        sweeps = [("decay_vs_horizon", [{"bars": b} for b in DECAY_BARS] + [{"seconds": s} for s in DECAY_SECONDS]),
                  ("decay_vs_delay", [{"bars": 3, "delay_s": s} for s in DELAY_SECONDS] + [{"bars": 3, "delay_bars": k} for k in DELAY_BARS])]
        for name, hs in sweeps:
            for h in hs:
                vals, ach = {}, []
                for d, df in sessions.items():
                    lp = horizon_labels(df, h)
                    vals[d] = session_stat(stat, sf[d], lp["y"], bases[d])[0] * es
                    ach += list(lp["delay"][np.isfinite(lp["y"])])
                fin = [x for x in vals.values() if np.isfinite(x)]
                vo[name][hkey(h)] = {"mean_stat_adj": float(np.mean(fin)) if fin else None, "sessions_positive": int(sum(x > 0 for x in fin)),
                                     "n_sessions": len(fin), "median_achieved_delay_s": float(np.median(ach)) if ach else None, "per_session": vals}
        vo["delay_buckets_b3"] = _delay_buckets(stat, es, sessions, sf, bases, seed)
        out["variants"][v["name"]] = vo
    out = _rnd(out)
    os.makedirs(led("results"), exist_ok=True)
    _jdump(out, led(f"results/diag_{hid}.json"), indent=1, sort_keys=True)
    return out


DELAY_EDGES = [-1.0, 0.0, 0.25, 0.5, 1.0, 2.0, 5.0, 15.0, 30.0, 60.0, 1e9]


def _pooled(stat, z, y, ys):
    ok = np.isfinite(z) & np.isfinite(y)
    if ok.sum() < 30:
        return float("nan")
    if stat == "ic_r0":
        d = math.sqrt(float(np.sum(z[ok] ** 2)) * float(np.sum(y[ok] ** 2)))
        return float(np.sum(z[ok] * y[ok]) / d) if d > 0 else float("nan")
    s = np.sign(z[ok])
    return float(np.mean(s * (y[ok] - ys[ok]))) if (s != 0).sum() >= 30 else float("nan")


def _delay_buckets(stat, es, sessions, sf, bases, seed, B=500):
    """Predictive power as a function of the ACHIEVED delay, using only real prints. For every decision bar i the delayed
    entry is the close of bar i+1 (delay = duration of bar i+1). Bars are bucketed by that observed delay, and within each
    bucket the same decision bars are scored three ways: nominal entry (open of i+1, delay ~ 0) to the same end bar, delayed
    entry to the same end bar, and the 'missed leg' open(i+1) -> close(i+1) that the delay gives up. Pooled across sessions
    with a session-cluster bootstrap; zero-duration siblings (delay 0) are one source event, not independent."""
    parts = {}
    for d, df in sessions.items():
        lp = label_paths(df, bars=3, delay_bars=1)
        op, cl = df["fut_open"].to_numpy(float), df["fut_close"].to_numpy(float)
        n = len(df)
        last = lp["last"]
        okl = (last >= 0)
        y_n = np.full(n, np.nan)
        y_n[okl] = cl[last[okl]] - op[np.where(okl)[0] + 1]
        miss = np.full(n, np.nan)
        miss[:-1] = cl[1:] - op[1:]
        m = bases[d] & np.isfinite(sf[d]) & okl
        ctr = lambda a: a - np.nanmean(a[bases[d] & np.isfinite(a)])
        parts[d] = {"z": np.where(m, sf[d] * es, np.nan), "dly": lp["delay"], "yd": np.where(m, lp["y"], np.nan), "yn": np.where(m, y_n, np.nan),
                    "ym": np.where(m, miss, np.nan), "cd": np.where(m, ctr(lp["y"]), np.nan), "cn": np.where(m, ctr(y_n), np.nan), "cm": np.where(m, ctr(miss), np.nan)}
    names = list(parts)
    rng = np.random.default_rng(seed)
    out = {}
    for lo, hi in zip(DELAY_EDGES[:-1], DELAY_EDGES[1:]):
        lab = "delay_0s_same_instant_sibling" if lo < 0 else f"delay_{lo:g}_to_{hi:g}s"
        sel = {d: ((parts[d]["dly"] > lo) & (parts[d]["dly"] <= hi)) for d in names}
        def val(ds, key, ckey):
            z = np.concatenate([parts[d]["z"][sel[d]] for d in ds])
            y = np.concatenate([parts[d][key][sel[d]] for d in ds])
            c = np.concatenate([parts[d][ckey][sel[d]] for d in ds])
            return _pooled(stat, z, y, y - c)
        n = int(sum(np.isfinite(parts[d]["z"][sel[d]]).sum() for d in names))
        row = {"n_bars_pooled_not_independent": n, "sessions_with_bars": int(sum(np.isfinite(parts[d]["z"][sel[d]]).any() for d in names))}
        if n >= 60:
            for nm, key, ck in (("delayed_entry_close_i1", "yd", "cd"), ("nominal_entry_same_end", "yn", "cn"), ("missed_leg_open_to_close_i1", "ym", "cm")):
                v0 = val(names, key, ck)
                bs = []
                for _ in range(B):
                    pick = [names[k] for k in rng.integers(0, len(names), len(names))]
                    bs.append(val(pick, key, ck))
                bs = np.array([x for x in bs if np.isfinite(x)])
                row[nm] = {"value": v0, "ci95": [float(np.percentile(bs, 2.5)), float(np.percentile(bs, 97.5))] if len(bs) > 20 else None}
        out[lab] = row
    return out


def _spearman(a, b):
    ra, rb = pd.Series(a).rank().to_numpy(), pd.Series(b).rank().to_numpy()
    return float(np.corrcoef(ra, rb)[0, 1])


def redundancy(items, ds, horizon_bars=3):
    """Feature correlation / redundancy: per-session Pearson and Spearman correlation of raw feature series (valid base bars),
    averaged over sessions, plus the incremental (partial) correlation of each feature with the forward move controlling for another.
    items: 'HID:variant' (registered formula) or 'expr:<DSL formula over dataset columns>'. Descriptive only."""
    regs = {r["spec"]["hypothesis_id"]: r["spec"] for r in _read_jsonl(led("hypotheses.jsonl"))}
    cols = set(ds.load(ds.allowed[0]).columns)
    feats = {}
    for it in items:
        if it.startswith("expr:"):
            expr, name = it[5:], it
        else:
            hid, vn = it.split(":", 1)
            if hid not in regs:
                raise RegistrationError(f"{hid} is not registered")
            vv = next((x for x in regs[hid]["variants"] if x["name"] == vn), None)
            if vv is None:
                raise RegistrationError(f"variant {vn!r} not found in {hid}")
            expr, name = _expr(regs[hid], vv), it
        tree, _ = parse_formula(expr, cols)
        feats[name] = tree
    names = list(feats)
    dl = list(ds.allowed)
    pear = {a: {b: [] for b in names} for a in names}
    spear = {a: {b: [] for b in names} for a in names}
    incr = {a: {b: [] for b in names} for a in names}
    for d in dl:
        df = ds.load(d)
        base = base_mask(df)
        F = {n: eval_formula(t, df).to_numpy(float) for n, t in feats.items()}
        y = label_paths(df, bars=horizon_bars)["y"]
        for a in names:
            for b in names:
                ok = base & np.isfinite(F[a]) & np.isfinite(F[b])
                if ok.sum() >= 30 and np.std(F[a][ok]) > 0 and np.std(F[b][ok]) > 0:
                    pear[a][b].append(float(np.corrcoef(F[a][ok], F[b][ok])[0, 1]))
                    spear[a][b].append(_spearman(F[a][ok], F[b][ok]))
                if a != b:
                    ok3 = ok & np.isfinite(y)
                    if ok3.sum() >= 30 and min(np.std(F[a][ok3]), np.std(F[b][ok3]), np.std(y[ok3])) > 0:
                        ryb, rya, rab = (float(np.corrcoef(F[b][ok3], y[ok3])[0, 1]), float(np.corrcoef(F[a][ok3], y[ok3])[0, 1]),
                                         float(np.corrcoef(F[a][ok3], F[b][ok3])[0, 1]))
                        den = math.sqrt(max(1e-12, (1 - rya ** 2) * (1 - rab ** 2)))
                        incr[a][b].append((ryb - rya * rab) / den)
    m = lambda dct: {a: {b: (float(np.mean(v)) if v else None) for b, v in row.items()} for a, row in dct.items()}
    return _rnd({"sessions": len(dl), "features": names, "pearson_mean_over_sessions": m(pear), "spearman_mean_over_sessions": m(spear),
                 "partial_corr_of_column_feature_with_forward_move_controlling_for_row_feature": m(incr), "forward_move_horizon_bars": horizon_bars,
                 "note": "descriptive; in-sample; not a test; |corr|>0.7 means the features are largely redundant"})


# ----------------------------------------------------------------------------- tick-level study (Development extract only)
TICK_DIRNAME = "dev_ticks"
TICK_HID_RE = re.compile(r"^H-TS\d{2}-\d{2}$")
RISK_FREE = 0.065            # frozen production residual configuration (verified: reproduces the exported expected prices exactly)
ANCHOR_MIN = 570             # 09:30 IST
SESSION_END_MIN = 930        # 15:30 IST
MAX_OPT_AGE_US = 2_000_000   # contract: maxQuoteAgeMs = 2000
SLIP = 0.1
LOT = 65
RULE8_LO, RULE8_HI = 100.0, 150.0
COST_TABLE = {"brokerage_per_order": 20.0, "stt_sell": 0.001, "exch_txn": 0.0003503, "sebi": 1e-6, "stamp_buy": 0.00003, "gst": 0.18,
              "note": "ASSUMPTION table awaiting owner confirmation; results are shown at x0.5, x1.0, x1.5"}
IST_TZ = dt.timezone(dt.timedelta(hours=5, minutes=30))


def _ncdf(x):
    return 0.5 * math.erfc(-x / math.sqrt(2.0))


def bsm_price(side, S, K, T, r, v):
    sq = math.sqrt(T)
    d1 = (math.log(S / K) + (r + 0.5 * v * v) * T) / (v * sq)
    d2 = d1 - v * sq
    df = math.exp(-r * T)
    return S * _ncdf(d1) - K * df * _ncdf(d2) if side == "C" else K * df * _ncdf(-d2) - S * _ncdf(-d1)


def bsm_delta(side, S, K, T, r, v):
    d1 = (math.log(S / K) + (r + 0.5 * v * v) * T) / (v * math.sqrt(T))
    return _ncdf(d1) if side == "C" else _ncdf(d1) - 1.0


def bsm_iv(side, mkt, S, K, T, r):
    """Production contract: bisection on [1e-4, 5], 80 iterations, price tol 1e-7 (AdaptiveResearchPricing.SolveIv)."""
    if not (mkt > 0 and S > 0 and K > 0 and T > 0):
        return None
    lo, hi = 1e-4, 5.0
    if mkt < bsm_price(side, S, K, T, r, lo) - 1e-9 or mkt > bsm_price(side, S, K, T, r, hi) + 1e-9:
        return None
    for _ in range(80):
        mid = (lo + hi) / 2
        p = bsm_price(side, S, K, T, r, mid)
        if abs(p - mkt) < 1e-7:
            return mid
        lo, hi = (mid, hi) if p < mkt else (lo, mid)
    return (lo + hi) / 2


def years_to_expiry(expiry_iso, t_us):
    """TimeToExpiry.YearsUntilExpiry: expiry 15:30 IST, floor of 2 minutes, calendar days / 365."""
    ex = dt.datetime.combine(dt.date.fromisoformat(expiry_iso), dt.time(15, 30), IST_TZ)
    now = dt.datetime.fromtimestamp(t_us / 1e6, dt.timezone.utc)
    return max((ex - now).total_seconds(), 120.0) / 86400.0 / 365.0


def iso_us(series):
    return ((pd.to_datetime(series, utc=True, format="ISO8601") - pd.Timestamp("1970-01-01", tz="UTC")) // pd.Timedelta(microseconds=1)).to_numpy("int64")


class Series:
    """Observed ticks of one token ordered by (AvailableAt, id). Lookups never interpolate."""

    def __init__(self, t, ltp, bid, ask, bq, aq):
        self.t, self.ltp, self.bid, self.ask, self.bq, self.aq = t, ltp, bid, ask, bq, aq
        two = np.isfinite(bid) & np.isfinite(ask) & (bid > 0) & (ask > bid)
        m = np.where(two, (bid + ask) / 2.0, np.nan)
        idx = np.where(two, np.arange(len(t)), 0)
        np.maximum.accumulate(idx, out=idx)
        self.mid = np.where(np.cumsum(two) > 0, m[idx], np.nan)   # last observed two-sided mid, carried forward (an observed value, not interpolated)

    def last_le(self, t):
        return int(np.searchsorted(self.t, t, side="right")) - 1

    def first_gt(self, t):
        i = int(np.searchsorted(self.t, t, side="right"))
        return i if i < len(self.t) else -1

    def quote_le(self, t, max_age_us=None, need_ask=True):
        """Latest two-sided quote with AvailableAt <= t (scanning back over one-sided rows), or None."""
        i = self.last_le(t)
        while i >= 0:
            b, a = self.bid[i], self.ask[i]
            if np.isfinite(b) and np.isfinite(a) and b > 0 and a > b:
                if max_age_us is not None and t - self.t[i] > max_age_us:
                    return None
                return i
            if max_age_us is not None and t - self.t[i] > max_age_us:
                return None
            i -= 1
        return None


class TickDay:
    def __init__(self, date, inst, series):
        self.date, self.inst, self.s = date, inst, series
        self.fut = inst.loc[inst.instrument_type == "1", "token"].iloc[0]
        self.spot = inst.loc[inst.instrument_type == "0", "token"].iloc[0]
        opt = inst[inst.instrument_type == "2"].copy()
        self.opt = opt
        self.expiry = str(opt["expiry"].iloc[0])

    def token(self, side, strike):
        m = self.opt[(self.opt.option_type == ("1" if side == "C" else "2")) & (self.opt.strike == float(strike))]
        return None if m.empty else m["token"].iloc[0]


class TickStore:
    """Serves only the verified Development tick extract. Every access is date-checked against the same approved partition as bars."""

    def __init__(self, ds):
        self.ds = ds
        self.dir = os.path.join(ds.home, TICK_DIRNAME)
        mp = os.path.join(self.dir, "MANIFEST_dev_ticks.json")
        if not os.path.isfile(mp):
            raise FileNotFoundError(f"tick manifest not found: {mp}")
        self.manifest = _jload(mp)
        if tuple(self.manifest["approved_dates"]) != tuple(ds.allowed):
            raise PartitionError("tick manifest dates differ from the approved Development partition")
        self._cache = {}

    def path(self, date):
        self.ds.check(date)
        return os.path.join(self.dir, f"ticks_{date}.sqlite")

    def verify(self):
        import sqlite3
        out = {"files": {}, "problems": []}
        names = {n for n in os.listdir(self.dir) if n.endswith(".sqlite")}
        allowed = {f"ticks_{d}.sqlite" for d in self.ds.allowed}
        if names != allowed:
            out["problems"].append(f"unexpected/missing files: {sorted(names ^ allowed)}")
        for d in self.ds.allowed:
            m = self.manifest["dates"].get(d)
            p = self.path(d)
            if m is None or not os.path.isfile(p):
                out["problems"].append(f"{d}: missing")
                continue
            ok_sum = _sha_file(p) == m["sha256"]
            con = sqlite3.connect(f"file:{p}?mode=ro", uri=True)
            n, lo, hi = con.execute("select count(*), min(avail_ts_us), max(avail_ts_us) from ticks").fetchone()
            toks = {r[0] for r in con.execute("select distinct token from ticks")}
            inst = {r[0] for r in con.execute("select token from instruments")}
            wl = [dt.datetime.fromisoformat(x) for x in m["window_utc"]]
            wlo, whi = int(wl[0].timestamp() * 1e6), int(wl[1].timestamp() * 1e6)
            outside = con.execute("select count(*) from ticks where recv_ts_us < ? or recv_ts_us > ? or exch_ts_us < ? or exch_ts_us > ?", (wlo, whi, wlo, whi)).fetchone()[0]
            wrong_avail = con.execute("select count(*) from ticks where avail_ts_us != max(exch_ts_us, recv_ts_us)").fetchone()[0]
            other_day = con.execute("select count(*) from ticks where date(avail_ts_us/1000000, 'unixepoch', '+330 minutes') != ?", (d,)).fetchone()[0]
            con.close()
            row = {"rows": n, "manifest_rows": m["rows"], "sha256_ok": ok_sum, "tokens_subset_of_instruments": toks <= inst, "outside_session_window": outside,
                   "avail_ne_max_recv_exch": wrong_avail, "ticks_on_other_calendar_day": other_day,
                   "first_utc": dt.datetime.fromtimestamp(lo / 1e6, dt.timezone.utc).isoformat(), "last_utc": dt.datetime.fromtimestamp(hi / 1e6, dt.timezone.utc).isoformat()}
            out["files"][d] = row
            if not (ok_sum and n == m["rows"] and toks <= inst and outside == 0 and wrong_avail == 0 and other_day == 0):
                out["problems"].append(f"{d}: {row}")
        # bar-side identity cross-check: every option token used by the production bars exists in the extract
        for d in self.ds.allowed:
            day = self.day(d)
            bw = self.ds.load(d)
            used = set()
            for c in ("band_ce_tokens", "band_pe_tokens"):
                for cell in bw[c].dropna():
                    used |= set(str(cell).split(";"))
            for c in ("centre_ce_token", "centre_pe_token"):
                used |= {str(int(x)) for x in pd.to_numeric(bw[c], errors="coerce").dropna()}
            missing = used - set(day.inst["token"])
            if missing:
                out["problems"].append(f"{d}: bar option tokens missing from extract: {sorted(missing)[:5]}")
        out["checked_dates"] = len(self.ds.allowed)
        out["isolation"] = {"approved_dates": list(self.ds.allowed), "files_present": sorted(names)}
        out["ok"] = not out["problems"]
        return out

    def day(self, date):
        import sqlite3
        if date in self._cache:
            return self._cache[date]
        p = self.path(date)
        con = sqlite3.connect(f"file:{p}?mode=ro", uri=True)
        inst = pd.read_sql("select * from instruments", con)
        tk = pd.read_sql("select id, token, avail_ts_us, ltp, bid, ask, bid_qty, ask_qty from ticks order by avail_ts_us, id", con)
        con.close()
        series = {}
        for tok, g in tk.groupby("token", sort=False):
            series[tok] = Series(g["avail_ts_us"].to_numpy("int64"), g["ltp"].to_numpy(float), g["bid"].to_numpy(float), g["ask"].to_numpy(float),
                                 pd.to_numeric(g["bid_qty"], errors="coerce").to_numpy(float), pd.to_numeric(g["ask_qty"], errors="coerce").to_numpy(float))
        day = TickDay(date, inst, series)
        self._cache[date] = day
        return day


def _sha_file(p):
    h = hashlib.sha256()
    with open(p, "rb") as f:
        for b in iter(lambda: f.read(1 << 20), b""):
            h.update(b)
    return h.hexdigest()


def session_end_us(date):
    d = dt.date.fromisoformat(date)
    return int(dt.datetime.combine(d, dt.time(15, 30), IST_TZ).timestamp() * 1e6)


def tick_response(fs, t_sig, delay, hold_s, end_us, kind="ltp"):
    """Futures response after an entry delay and a holding horizon. NEVER interpolates.
    delay == 'earliest': entry = first observed print strictly after t_sig (t_e is that print's time).
    delay seconds > 0 : t_e = t_sig + delay, entry = latest observed print <= t_e.  End = latest print <= t_e + hold.
    Returns (entry, end, t_e, t_x, up_excursion, down_excursion) or None."""
    px = fs.ltp if kind == "ltp" else fs.mid
    if delay == "earliest":
        j = fs.first_gt(t_sig)
        if j < 0:
            return None
        t_e, entry = int(fs.t[j]), px[j]
    else:
        t_e = int(t_sig + round(delay * 1e6))
        i = fs.last_le(t_e)
        if i < 0:
            return None
        entry = px[i]
    t_x = int(t_e + round(hold_s * 1e6))
    if t_x > end_us:
        return None
    k = fs.last_le(t_x)
    if k < 0 or not np.isfinite(entry) or not np.isfinite(px[k]):
        return None
    a = fs.last_le(t_e)
    seg = px[a + 1:k + 1] if k > a else np.array([])
    seg = seg[np.isfinite(seg)]
    up = float(np.max(seg) - entry) if len(seg) else 0.0
    dn = float(entry - np.min(seg)) if len(seg) else 0.0
    return entry, px[k], t_e, t_x, max(up, 0.0), max(dn, 0.0)


def tick_labels(df, day, tsig_us, delay, hold_s, kind="ltp"):
    """Per-bar arrays aligned to the bar table: response y (points), elapsed (t_x - t_sig seconds), achieved delay (t_e - t_sig), excursions."""
    n = len(df)
    y, el, dly, up, dn = (np.full(n, np.nan) for _ in range(5))
    fs = day.s[day.fut]
    end_us = session_end_us(day.date)
    for i in range(n):
        r = tick_response(fs, int(tsig_us[i]), delay, hold_s, end_us, kind)
        if r is None:
            continue
        entry, end, t_e, t_x, u, d_ = r
        y[i], el[i], dly[i], up[i], dn[i] = end - entry, (t_x - tsig_us[i]) / 1e6, (t_e - tsig_us[i]) / 1e6, u, d_
    return {"y": y, "elapsed": el, "delay": dly, "up": up, "dn": dn}


def tick_dir_stats(f_std, es, lab, base):
    d = np.sign(f_std) * es
    y = lab["y"]
    ok = base & np.isfinite(f_std) & np.isfinite(y) & (d != 0)
    if ok.sum() < 30:
        return None
    dd, yy = d[ok], y[ok]
    mfe = np.where(dd > 0, lab["up"][ok], lab["dn"][ok])
    mae = np.where(dd > 0, lab["dn"][ok], lab["up"][ok])
    nz = yy != 0
    hit = float(np.mean(np.sign(yy[nz]) == dd[nz])) if nz.sum() else float("nan")
    pu, pdn = float(np.mean(yy[nz] > 0)), float(np.mean(dd[nz] > 0))
    exp_hit = pdn * pu + (1 - pdn) * (1 - pu)
    return {"n_active": int(ok.sum()), "hit_rate": hit, "hit_excess": hit - exp_hit, "mean_directed_move": float(np.mean(dd * yy)),
            "mfe_mean": float(np.mean(mfe)), "mae_mean": float(np.mean(mae)), "zero_response_share": float(np.mean(~nz))}


def tick_signals(df):
    """t_sig per bar = the completing futures tick's AvailableAt (exact microseconds)."""
    return iso_us(df["end_utc"])


# ---- residual reconstruction (production model) and alternative formulations
def basket_strikes(df, variant):
    k = float(df["resid_atm_center_strike"].dropna().iloc[0])
    return [k] if variant == "atm" else [k - 100, k - 50, k, k + 50, k + 100]


def anchor_state(day, df, variant):
    """Frozen 09:30 anchor rebuilt from ticks: F0 (futures last at 09:30), S0 = F0 + (modeled - fut_close) from the export, per-contract mid and IV."""
    d = dt.date.fromisoformat(day.date)
    a_us = int(dt.datetime.combine(d, dt.time(9, 30), IST_TZ).timestamp() * 1e6)
    fs = day.s[day.fut]
    ok = df[df["resid_atm_ce_actual"].notna()]
    delta = float(ok.iloc[0]["resid_atm_modeled_weekly_underlying"] - ok.iloc[0]["fut_close"])
    F0 = float(fs.ltp[fs.last_le(a_us)])
    S0 = F0 + delta
    F0q = None
    qi = fs.quote_le(a_us)
    if qi is not None:
        F0q = float((fs.bid[qi] + fs.ask[qi]) / 2)
    T0 = years_to_expiry(day.expiry, a_us)
    comps = {"C": [], "P": []}
    for side in ("C", "P"):
        for k in basket_strikes(df, variant):
            tok = day.token(side, k)
            s = day.s[tok]
            qi = s.quote_le(a_us, max_age_us=5_000_000)
            if qi is None:
                return None
            mid = float((s.bid[qi] + s.ask[qi]) / 2)
            v = bsm_iv(side, mid, S0, k, T0, RISK_FREE)
            if v is None:
                return None
            comps[side].append({"token": tok, "strike": k, "mid0": mid, "iv": v})
    return {"a_us": a_us, "F0": F0, "F0q": F0q, "S0": S0, "delta": delta, "comps": comps}


def residual_reading(day, anc, t_us, mode="frozen"):
    """Directional residual % at bar end t_us. mode frozen = production; sync = each option mid vs model priced at the futures LTP as of THAT quote's time;
    quotemid = model priced with the futures L1 quote mid instead of the last trade."""
    fs = day.s[day.fut]
    t_ms = t_us - t_us % 1000
    out = {}
    for side in ("C", "P"):
        act = exp = base = 0.0
        for c in anc["comps"][side]:
            s = day.s[c["token"]]
            qi = s.quote_le(t_ms, max_age_us=5_000_000)
            if qi is None:
                return None
            mid = float((s.bid[qi] + s.ask[qi]) / 2)
            tq = int(s.t[qi])
            if mode == "sync":
                fi = fs.last_le(tq)
                if fi < 0:
                    return None
                S = anc["S0"] + (float(fs.ltp[fi]) - anc["F0"])
                T = years_to_expiry(day.expiry, tq)
            elif mode == "quotemid":
                fq = fs.quote_le(t_us)
                if fq is None or anc["F0q"] is None:
                    return None
                S = anc["S0"] + (float((fs.bid[fq] + fs.ask[fq]) / 2) - anc["F0q"])
                T = years_to_expiry(day.expiry, t_ms)
            else:
                fi = fs.last_le(t_us)
                S = anc["S0"] + (float(fs.ltp[fi]) - anc["F0"])
                T = years_to_expiry(day.expiry, t_ms)
            act += mid
            exp += bsm_price(side, S, c["strike"], T, RISK_FREE, c["iv"])
            base += c["mid0"]
        out[side] = 100.0 * (act - exp) / base
    return out["C"] - out["P"]


def alt_feature(df, day, variant, mode):
    """rsum(adjacent directional residual delta, 3) rebuilt from ticks; defined only where the production export has the residual."""
    anc = anchor_state(day, df, variant)
    n = len(df)
    dirp = np.full(n, np.nan)
    if anc is None:
        return np.full(n, np.nan), dirp
    avail = df[f"resid_{variant}_available"].astype(str).str.lower().isin(["true", "1"]).to_numpy() if f"resid_{variant}_available" in df.columns else df[f"resid_{variant}_ce_actual"].notna().to_numpy()
    tsig = tick_signals(df)
    for i in range(n):
        if avail[i]:
            r = residual_reading(day, anc, int(tsig[i]), mode)
            if r is not None:
                dirp[i] = r
    delta = pd.Series(dirp).diff().to_numpy()
    feat = pd.Series(delta).rolling(3, min_periods=3).sum().to_numpy()
    return feat, dirp


# ---- option translation
def cost_rupees(buy_val, sell_val, mult=1.0):
    c = COST_TABLE
    brk = 2 * c["brokerage_per_order"]
    exch = c["exch_txn"] * (buy_val + sell_val)
    sebi = c["sebi"] * (buy_val + sell_val)
    gst = c["gst"] * (brk + exch + sebi)
    return mult * (brk + c["stt_sell"] * sell_val + exch + sebi + c["stamp_buy"] * buy_val + gst)


def select_contract(day, side, t_e, t_sig, fut_ltp_at_sig):
    """Rule 8: eligible = fresh two-sided (age<=2000 ms), spread<=2% of ask, displayed ask qty>=lot, ask in [100,150]; rank |ask-125|, centre distance, strike, token."""
    centre = 50.0 * round(fut_ltp_at_sig / 50.0)
    best = None
    opt = day.opt[day.opt.option_type == ("1" if side == "C" else "2")]
    for _, r in opt.iterrows():
        s = day.s.get(r["token"])
        if s is None:
            continue
        qi = s.quote_le(t_e, max_age_us=MAX_OPT_AGE_US)
        if qi is None:
            continue
        b, a, aq = s.bid[qi], s.ask[qi], s.aq[qi]
        if not (RULE8_LO <= a <= RULE8_HI) or (a - b) / a > 0.02 or not (np.isfinite(aq) and aq >= LOT):
            continue
        key = (abs(a - 125.0), abs(r["strike"] - centre), r["strike"], str(r["token"]))
        if best is None or key < best[0]:
            best = (key, r["token"], float(r["strike"]), qi, float(a), float(b))
    return best


def option_response(day, side, t_sig, t_e, hold_s, fut_ltp_sig, costmult=1.0):
    sel = select_contract(day, side, t_e, t_sig, fut_ltp_sig)
    if sel is None:
        return {"status": "unavailable"}
    _, tok, strike, qi, ask, bid = sel
    s = day.s[tok]
    t_x = int(t_e + round(hold_s * 1e6))
    ist_min = lambda t: (dt.datetime.fromtimestamp(t / 1e6, dt.timezone.utc).astimezone(IST_TZ).hour * 60 + dt.datetime.fromtimestamp(t / 1e6, dt.timezone.utc).astimezone(IST_TZ).minute)
    if t_x > int(dt.datetime.combine(dt.date.fromisoformat(day.date), dt.time(15, 10), IST_TZ).timestamp() * 1e6):
        return {"status": "outside_window"}
    xi = s.quote_le(t_x, max_age_us=MAX_OPT_AGE_US)
    if xi is None:
        return {"status": "unresolved", "token": tok}
    bid_x, ask_x = float(s.bid[xi]), float(s.ask[xi])
    entry, exit_ = ask + SLIP, bid_x - SLIP
    gross = exit_ - entry
    buy_v, sell_v = entry * LOT, exit_ * LOT
    return {"status": "ok", "token": tok, "strike": strike, "entry_ask": ask, "entry_bid": bid, "exit_bid": bid_x,
            "mid_resp": (bid_x + ask_x) / 2 - (ask + bid) / 2, "ask_bid_resp": gross, "net_per_lot": gross * LOT - cost_rupees(buy_v, sell_v, costmult),
            "cost_per_lot": cost_rupees(buy_v, sell_v, costmult), "entry_spread_pct": (ask - bid) / ask}


TICK_SPEC_FIELDS = ["hypothesis_id", "title", "economic_mechanism", "kind", "variants", "horizons", "expected_sign", "primary_statistic",
                    "baseline_and_controls", "success_criteria", "rejection_criteria", "permitted_partition", "required_metrics", "feature_formula"]


def tick_hkey(h):
    d = "earliest" if h.get("delay") == "earliest" else f"d{h['delay_s']:g}"
    return f"{d}|h{h['hold_s']:g}" + (f"|{h['metric']}" if "metric" in h else "")


def n_tests_tick(spec):
    return len(spec["variants"]) * len(spec["horizons"])


def register_tick(spec, ds):
    cyc = cycle()
    regs = _read_jsonl(led("hypotheses.jsonl"))
    for fld in TICK_SPEC_FIELDS:
        if fld not in spec or spec[fld] in (None, "", [], {}):
            raise RegistrationError(f"missing required field {fld!r}")
    if not TICK_HID_RE.match(spec["hypothesis_id"]):
        raise RegistrationError("tick hypothesis_id must look like H-TS01-01")
    if any(r["spec"]["hypothesis_id"] == spec["hypothesis_id"] for r in regs):
        raise RegistrationError("hypothesis id already registered; a change is a new hypothesis")
    if spec["permitted_partition"] != "development":
        raise RegistrationError("only the development partition is permitted")
    if spec["kind"] not in ("decay", "artifact", "option"):
        raise RegistrationError("kind must be decay, artifact or option")
    if len(regs) + 1 > cyc["budget"]["max_hypotheses"]:
        raise RegistrationError("hypothesis budget exhausted")
    used = sum(n_tests_tick(r["spec"]) if "kind" in r["spec"] else n_tests(r["spec"]) for r in regs)
    if used + n_tests_tick(spec) > cyc["budget"]["max_total_tests"]:
        raise RegistrationError(f"test budget exceeded ({used}+{n_tests_tick(spec)} > {cyc['budget']['max_total_tests']})")
    for h in spec["horizons"]:
        if set(h) - {"delay", "delay_s", "hold_s", "metric"}:
            raise RegistrationError(f"unknown horizon keys {sorted(set(h) - {'delay', 'delay_s', 'hold_s', 'metric'})}")
        if ("delay" in h) == ("delay_s" in h) or (h.get("delay", "earliest") != "earliest") or h.get("delay_s", 1) <= 0 or h.get("hold_s", 0) <= 0:
            raise RegistrationError("each horizon needs delay='earliest' XOR delay_s>0, and hold_s>0")
    sc = spec["success_criteria"]
    for k in ("min_sessions_same_sign", "ci_level", "fdr_q"):
        if k not in sc:
            raise RegistrationError(f"success_criteria.{k} is required")
    cols = set(ds.load(ds.allowed[0]).columns)
    for m in spec["required_metrics"]:
        if m not in cols:
            raise RegistrationError(f"required metric/column {m!r} not in the dataset")
    seed = int(_sha(spec["hypothesis_id"].encode())[:6], 16)
    for v in spec["variants"]:
        if "name" not in v:
            raise RegistrationError("each variant needs a name")
        if spec["kind"] == "artifact":
            if v.get("alt") not in ("sync", "quotemid", "frozen") or v.get("basket") not in ("atm", "band"):
                raise RegistrationError("artifact variants need alt in sync/quotemid/frozen and basket atm/band")
        else:
            tree, used_cols = parse_formula(_expr(spec, v), cols)
            if set(used_cols) - set(spec["required_metrics"]):
                raise RegistrationError("formula uses columns not declared in required_metrics")
            causality_check(tree, ds.load(ds.allowed[0]), seed)
    prev = regs[-1]["reg_hash"] if regs else "GENESIS"
    body = {"spec": spec, "dataset_version": ds.version, "tool_version": tool_version(), "code_ref": code_ref(), "prev_hash": prev,
            "search_budget_accounting": {"tests_this_hypothesis": n_tests_tick(spec), "tests_used_before": used,
                                         "tests_budget": cyc["budget"]["max_total_tests"], "hypotheses_budget": cyc["budget"]["max_hypotheses"]}}
    rec = dict(body, reg_hash=_sha(_canon(body).encode()), seq=len(regs) + 1, registered_utc=dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds"))
    _append_jsonl(led("hypotheses.jsonl"), rec)
    return rec


def _tick_feats(spec, ds, tstore, sessions):
    cols = set(ds.load(ds.allowed[0]).columns)
    feats, extra = {}, {}
    for v in spec["variants"]:
        if spec["kind"] == "artifact":
            f = {}
            for d, df in sessions.items():
                feat, _ = alt_feature(df, tstore.day(d), v["basket"], v["alt"])
                f[d] = feat
            feats[v["name"]] = f
        else:
            tree, _ = parse_formula(_expr(spec, v), cols)
            feats[v["name"]] = {d: eval_formula(tree, df).to_numpy(float) for d, df in sessions.items()}
    return feats


def _run_tick(spec, ds, tstore, seed):
    stat, es, sc = spec["primary_statistic"], spec["expected_sign"], spec["success_criteria"]
    dl = list(ds.allowed)
    sessions = {d: ds.load(d) for d in dl}
    std = _std(stat)
    bases = {d: base_mask(df) for d, df in sessions.items()}
    tsig = {d: tick_signals(df) for d, df in sessions.items()}
    feats_all = _tick_feats(spec, ds, tstore, sessions)
    res = {"hypothesis_id": spec["hypothesis_id"], "kind": spec["kind"], "primary_statistic": stat, "sessions": dl, "primary_tests": [],
           "notes": ["sub-second results are ordered by LOCAL ReceivedAt (exchange timestamps have 1-second resolution); they are local-observation-time measurements, not verified exchange-event timing",
                     "no interpolation: entry/end prices are the latest observed prints at or before the instants, 'earliest' is the first print strictly after the signal",
                     "pooled signals are NOT independent; the session is the unit of evidence"]}
    cache = {}
    for v in spec["variants"]:
        feats = feats_all[v["name"]]
        for h in spec["horizons"]:
            key = f"{v['name']}|{tick_hkey(h)}"
            delay = "earliest" if h.get("delay") == "earliest" else h["delay_s"]
            if spec["kind"] == "option":
                res["primary_tests"].append(_option_cell(spec, v, h, key, sessions, bases, feats, std, tsig, tstore, delay, seed))
                continue

            def labeler(d, df, delay=delay, h=h):
                ck = (d, str(delay), h["hold_s"])
                if ck not in cache:
                    cache[ck] = tick_labels(df, tstore.day(d), tsig[d], delay, h["hold_s"])
                lb = cache[ck]
                return lb["y"], lb["elapsed"], lb["delay"]
            t = _cell(spec, v, dict(h, _tick=True), key, sessions, bases, feats, std, labeler, seed)
            dstats = {}
            for d, df in sessions.items():
                lb = cache[(d, str(delay), h["hold_s"])]
                dstats[d] = tick_dir_stats(std(feats[d]), es, lb, bases[d])
            midv = []
            for d, df in sessions.items():
                lm = tick_labels(df, tstore.day(d), tsig[d], delay, h["hold_s"], "mid")
                midv.append(session_stat(stat, std(feats[d]), lm["y"], bases[d])[0])
            ms = _summ(midv, es, seed, sc["ci_level"])
            t["futures_quote_mid_response_sensitivity"] = {"mean_adj": ms.get("mean_adj"), "ci": ms.get("ci"), "sessions_same_sign": ms.get("sessions_same_sign"), "n_sessions": ms.get("n_sessions"),
                                                           "note": "same signal, response measured on the futures L1 quote mid instead of last trades (removes bid/ask bounce of trade prints); descriptive, not a counted test"}
            t["directional_per_session"] = dstats
            agg = {}
            for k in ("hit_excess", "hit_rate", "mean_directed_move", "mfe_mean", "mae_mean"):
                vals = [x[k] for x in dstats.values() if x]
                agg[k] = _summ(vals, 1, seed, sc["ci_level"]) if len(vals) >= 3 else None
            t["directional_aggregate"] = agg
            # quote-age buckets (descriptive): production max option-quote age at the signal bar
            qa = {}
            col = f"resid_{'atm' if 'atm' in v['name'] else 'band'}_max_quote_age_s"
            for lab, lo, hi in (("age_lt0.5s", 0, 0.5), ("age_0.5_0.9s", 0.5, 0.9), ("age_gt0.9s", 0.9, 99)):
                vals = []
                for d, df in sessions.items():
                    if col not in df.columns:
                        continue
                    age = pd.to_numeric(df[col], errors="coerce").to_numpy(float)
                    m = bases[d] & (age >= lo) & (age < hi)
                    lb = cache[(d, str(delay), h["hold_s"])]
                    vals.append(session_stat(stat, std(feats[d]), lb["y"], m)[0])
                qa[lab] = _summ(vals, es, seed, sc["ci_level"]) if len([x for x in vals if np.isfinite(x)]) >= 3 else None
            t["quote_age_sensitivity"] = {k: (x["mean_adj"] if x else None) for k, x in qa.items()}
            res["primary_tests"].append(t)
    return res


def _option_cell(spec, v, h, key, sessions, bases, feats, std, tsig, tstore, delay, seed):
    es, sc = spec["expected_sign"], spec["success_criteria"]
    metric = h["metric"]
    per, counts, opp, shifted = {}, {}, {}, {}
    pooled = []
    for d, df in sessions.items():
        day = tstore.day(d)
        fs = day.s[day.fut]
        f = std(feats[d])
        rows, opprows = [], []
        n_sig = n_unav = n_unres = 0
        for i in np.where(bases[d] & np.isfinite(f) & (f != 0))[0]:
            side = "C" if f[i] * es > 0 else "P"
            ts = int(tsig[d][i])
            if delay == "earliest":
                j = fs.first_gt(ts)
                if j < 0:
                    continue
                t_e = int(fs.t[j])
            else:
                t_e = int(ts + round(delay * 1e6))
            n_sig += 1
            fl = float(fs.ltp[fs.last_le(ts)])
            r = option_response(day, side, ts, t_e, h["hold_s"], fl)
            if r["status"] == "unavailable":
                n_unav += 1
                continue
            if r["status"] != "ok":
                n_unres += 1
                continue
            val = r["mid_resp"] if metric == "mid" else r["net_per_lot"] / LOT
            rows.append((i, val, r))
            # control: the OPPOSITE contract type at the same instant (should lose if the direction carries information)
            o = option_response(day, "P" if side == "C" else "C", ts, t_e, h["hold_s"], fl)
            if o["status"] == "ok":
                opprows.append(o["mid_resp"] if metric == "mid" else o["net_per_lot"] / LOT)
        per[d] = float(np.mean([x[1] for x in rows])) if len(rows) >= 30 else float("nan")
        opp[d] = float(np.mean(opprows)) if len(opprows) >= 30 else float("nan")
        counts[d] = {"signals": n_sig, "unavailable_rule8": n_unav, "unresolved_exit": n_unres, "scored": len(rows)}
        pooled += [x[2] for x in rows]
    summ = _summ(list(per.values()), 1, seed, sc["ci_level"])
    osum = _summ(list(opp.values()), 1, seed, sc["ci_level"])
    costs = {}
    if metric != "mid" and pooled:
        for m in (0.5, 1.0, 1.5):
            costs[f"x{m}"] = float(np.mean([(r["ask_bid_resp"] * LOT - cost_rupees((r["entry_ask"] + SLIP) * LOT, (r["exit_bid"] - SLIP) * LOT, m)) / LOT for r in pooled]))
    crit = {}
    if summ.get("mean_adj") is not None:
        crit["effect_in_expected_direction"] = summ["mean_adj"] > 0
        crit["sessions_same_sign"] = summ["sessions_same_sign"] >= sc["min_sessions_same_sign"]
        crit["ci_excludes_zero"] = summ["ci"][0] > 0
        crit["beats_opposite_contract_control"] = (osum.get("mean_adj") is None) or osum["mean_adj"] < summ["mean_adj"]
    return {"id": key, "variant": v, "horizon": h, "summary": summ, "p": summ["p_signflip"] if summ.get("p_signflip") is not None else 1.0, "criteria": crit,
            "per_session_stat": per, "opposite_contract_control": osum, "counts_by_session": counts,
            "pooled_mean_gross_ask_to_bid_per_unit": float(np.mean([r["ask_bid_resp"] for r in pooled])) if pooled else None,
            "pooled_mean_mid_response_per_unit": float(np.mean([r["mid_resp"] for r in pooled])) if pooled else None,
            "mean_net_per_unit_by_cost_multiplier": costs, "mean_entry_spread_pct": float(np.mean([r["entry_spread_pct"] for r in pooled])) if pooled else None,
            "pooled_scored_not_independent": len(pooled), "unit": "rupees per unit (mid) or net rupees per unit after costs (net); lot = 65"}


def evaluate_tick(hid, ds, tstore, reproduce=False):
    regs = _read_jsonl(led("hypotheses.jsonl"))
    r = next((x for x in regs if x["spec"]["hypothesis_id"] == hid), None)
    if r is None:
        raise RegistrationError(f"{hid} is not registered; evaluation refused")
    body = {k: r[k] for k in ("spec", "dataset_version", "tool_version", "code_ref", "prev_hash", "search_budget_accounting")}
    if _sha(_canon(body).encode()) != r["reg_hash"]:
        raise RegistrationError("registered specification was altered (hash mismatch)")
    if r["dataset_version"] != ds.version:
        raise RegistrationError("dataset version differs from the registered one")
    evals = _read_jsonl(led("evaluations.jsonl"))
    prior = [e for e in evals if e["hid"] == hid and e["status"] == "COMPLETED"]
    if prior and not reproduce:
        raise RegistrationError("already evaluated; use --reproduce")
    if reproduce and not prior:
        raise RegistrationError("nothing to reproduce yet")
    spec = r["spec"]
    seed = int(r["reg_hash"][:8], 16)
    started = dt.datetime.now(dt.timezone.utc).isoformat(timespec="seconds")
    ver = tstore.verify()
    if not ver["ok"]:
        raise PartitionError(f"tick extract failed verification: {ver['problems'][:2]}")
    out = _run_tick(spec, ds, tstore, seed)
    out["reg_hash"], out["dataset_version"], out["tick_manifest_script_sha256"] = r["reg_hash"], ds.version, tstore.manifest["script_sha256"]
    out = _rnd(out)
    h = _sha(_canon(out).encode())
    if reproduce:
        return {"reproduced": h == prior[-1]["output_hash"], "output_hash": h, "stored_hash": prior[-1]["output_hash"]}
    allp = [(e["hid"], t["id"], t["p"]) for e in evals if e["status"] == "COMPLETED" for t in e["primary_tests"]] + [(hid, t["id"], t["p"]) for t in out["primary_tests"]] + prior_evaluations()
    adj = bh_adjust([p for _, _, p in allp])
    mine = {tid: a for (hh, tid, _), a in zip(allp, adj) if hh == hid}
    sc = spec["success_criteria"]
    for t in out["primary_tests"]:
        t["bh_adj_provisional"] = mine[t["id"]]
        t["verdict"] = "SURVIVES_PREDICTION_SCREEN" if (t["criteria"] and all(t["criteria"].values()) and t["bh_adj_provisional"] <= sc["fdr_q"]) else "REJECTED"
    annotated = _sha(_canon(out).encode())
    os.makedirs(led("results"), exist_ok=True)
    _jdump(out, led(f"results/{hid}_{r['reg_hash'][:8]}.json"), indent=1, sort_keys=True)
    _append_jsonl(led("evaluations.jsonl"), {"seq": len(evals) + 1, "hid": hid, "reg_hash": r["reg_hash"], "status": "COMPLETED", "output_hash": h, "annotated_hash": annotated,
                                              "started_utc": started, "tests_run": n_tests_tick(spec), "primary_tests": [{"id": t["id"], "p": t["p"], "verdict": t["verdict"]} for t in out["primary_tests"]]})
    return {"output_hash": h, "tests": [{"id": t["id"], "mean_adj": t["summary"].get("mean_adj"), "p": t["p"], "bh_adj_provisional": t["bh_adj_provisional"], "verdict": t["verdict"]} for t in out["primary_tests"]]}


def diagnose_ticks(ds, tstore):
    """Descriptive Phase-3 diagnostics: exact reproduction of production inputs from ticks, and asynchrony / stale-price statistics."""
    out = {"kind": "DESCRIPTIVE_NOT_A_TEST", "reproduction": {}, "asynchrony": {}}
    allrows = []
    for d in ds.allowed:
        df = ds.load(d)
        day = tstore.day(d)
        fs = day.s[day.fut]
        tsig = tick_signals(df)
        ok = df["resid_atm_ce_actual"].notna().to_numpy()
        anc = anchor_state(day, df, "atm")
        rep = {"bars_with_atm_residual": int(ok.sum()), "fut_close_exact": 0, "ce_mid_exact": 0, "pe_mid_exact": 0, "directional_pct_within_1e-6": 0}
        ce_tok, pe_tok = day.token("C", df["resid_atm_center_strike"].dropna().iloc[0]), day.token("P", df["resid_atm_center_strike"].dropna().iloc[0])
        rows = []
        for i in np.where(ok)[0]:
            t = int(tsig[i])
            tm = t - t % 1000
            fi = fs.last_le(t)
            rep["fut_close_exact"] += int(abs(fs.ltp[fi] - df["fut_close"].iloc[i]) < 1e-9)
            qc, qp = day.s[ce_tok].quote_le(tm, 5_000_000), day.s[pe_tok].quote_le(tm, 5_000_000)
            if qc is not None:
                rep["ce_mid_exact"] += int(abs((day.s[ce_tok].bid[qc] + day.s[ce_tok].ask[qc]) / 2 - df["resid_atm_ce_actual"].iloc[i]) < 1e-9)
            if qp is not None:
                rep["pe_mid_exact"] += int(abs((day.s[pe_tok].bid[qp] + day.s[pe_tok].ask[qp]) / 2 - df["resid_atm_pe_actual"].iloc[i]) < 1e-9)
            if anc is not None:
                r = residual_reading(day, anc, t, "frozen")
                if r is not None and abs(r - df["resid_atm_directional_residual_pct"].iloc[i]) < 1e-6:
                    rep["directional_pct_within_1e-6"] += 1
            # asynchrony descriptors at the signal instant
            qf = fs.quote_le(t)
            ltp_age = (t - fs.t[fi]) / 1e6
            opt_age = max((tm - day.s[ce_tok].t[day.s[ce_tok].last_le(tm)]) / 1e6, (tm - day.s[pe_tok].t[day.s[pe_tok].last_le(tm)]) / 1e6)
            gap = float((fs.bid[qf] + fs.ask[qf]) / 2 - fs.ltp[fi]) if qf is not None else np.nan
            last_fut_before_opt = fs.t[fi] < min(day.s[ce_tok].t[day.s[ce_tok].last_le(tm)], day.s[pe_tok].t[day.s[pe_tok].last_le(tm)])
            rows.append((d, i, ltp_age, opt_age, gap, int(last_fut_before_opt)))
        out["reproduction"][d] = rep
        allrows += rows
    a = pd.DataFrame(allrows, columns=["date", "bar", "fut_last_trade_age_s", "opt_quote_age_s", "futmid_minus_ltp", "opt_updated_after_last_trade"])
    out["asynchrony"] = {"bars": int(len(a)), "fut_last_trade_age_s": a["fut_last_trade_age_s"].describe(percentiles=[.5, .9, .99]).round(4).to_dict(),
                         "opt_quote_age_s": a["opt_quote_age_s"].describe(percentiles=[.5, .9, .99]).round(4).to_dict(),
                         "futmid_minus_ltp_points": a["futmid_minus_ltp"].describe(percentiles=[.1, .5, .9]).round(4).to_dict(),
                         "share_bars_where_an_atm_option_quote_is_newer_than_the_last_futures_trade": float(a["opt_updated_after_last_trade"].mean())}
    return _rnd(out)


# ----------------------------------------------------------------------------- CLI
def cmd_diagnose(a):
    out = diagnose(a.hid, DevDataset())
    brief = {}
    for vn, vo in out["variants"].items():
        brief[vn] = {hk: {k: (x["mean_adj"] if x else None) for k, x in pv["aggregate_over_sessions"].items()} for hk, pv in vo["per_horizon"].items()}
    print(json.dumps({"saved": f"{ledger_name()}/results/diag_{a.hid}.json", "aggregate_means": brief}, indent=1))


def cmd_redundancy(a):
    print(json.dumps(redundancy(a.items, DevDataset(), a.horizon_bars), indent=1))


def cmd_verify_ticks(a):
    print(json.dumps(_rnd(TickStore(DevDataset()).verify()), indent=1))


def cmd_diagnose_ticks(a):
    ds = DevDataset()
    out = diagnose_ticks(ds, TickStore(ds))
    os.makedirs(led("results"), exist_ok=True)
    _jdump(out, led("results/diag_ticks.json"), indent=1, sort_keys=True)
    print(json.dumps(out["asynchrony"], indent=1))
    print(json.dumps({d: v for d, v in out["reproduction"].items()}, indent=0))


def cmd_register_tick(a):
    ds = DevDataset()
    r = register_tick(_jload(a.spec), ds)
    print(json.dumps({"registered": r["spec"]["hypothesis_id"], "reg_hash": r["reg_hash"], "accounting": r["search_budget_accounting"]}, indent=1))


def cmd_evaluate_tick(a):
    ds = DevDataset()
    print(json.dumps(_rnd(evaluate_tick(a.hid, ds, TickStore(ds), a.reproduce)), indent=1))


def cmd_inspect_dataset(a):
    ds = DevDataset()
    out = {"dataset_version": ds.version, "partition": "development", "dates": list(ds.allowed), "governance": ds.manifest.get("governance"),
           "checksums": ds.verify_checksums(), "sessions": []}
    for d in ds.allowed:
        df = ds.load(d)
        mm = ds.meta[d]
        out["sessions"].append({
            "date": d, "bars": len(df), "zero_duration_bars": int(df["ev_zero_duration"].sum()),
            "multi_bar_events": int(df.loc[df["sibling_count"] > 1, "event_id"].nunique()),
            "w10_dominated_windows": int(df["w10_dominated"].fillna(0).sum()), "dte_cal": int(df["dte_cal"].iloc[0]),
            "fut_symbol": mm["instruments"]["futures"]["symbol"], "weekly_expiry": mm["instruments"]["weekly_option_expiry"],
            "exposure_class": mm["governance"]["adr004_exposure_class"], "first_bar_end": df["end_ist"].iloc[0][11:19], "last_bar_end": df["end_ist"].iloc[-1][11:19]})
    out["event_columns"] = ["event_id", "sibling_ordinal", "sibling_count", "ev_zero_duration", "bar_source_tick_count", "bar_max_tick_share",
                            "w3/w5/w10_independent_events", "w3/w5/w10_max_event_share", "w3/w5/w10_dominated"]
    print(json.dumps(out, indent=1))


def cmd_inspect_metrics(a):
    ds = DevDataset()
    dic = pd.read_csv(os.path.join(ds.dev, "metric_dictionary.csv"))
    reg = _jload(os.path.join(ds.dev, "metric_registry_fixed13650-summary-v1.json"))
    reg = reg["metrics"] if isinstance(reg, dict) and "metrics" in reg else reg
    q = (a.search or "").lower()
    sel = dic[dic.apply(lambda r: q in " ".join(map(str, r.values)).lower(), axis=1)] if q else dic
    if a.column:
        sel = dic[dic["column"] == a.column]
    miss = {}
    if a.column or q:
        frames = [ds.load(d) for d in ds.allowed]
        for c in sel["column"].head(50):
            if c in frames[0].columns:
                miss[c] = float(np.mean([pd.to_numeric(f[c], errors="coerce").isna().mean() for f in frames]))
    rr = [m for m in reg if q in (str(m.get("Id", "")) + " " + str(m.get("description", ""))).lower()] if (q and a.registry) else []
    print(json.dumps({"dataset_columns": json.loads(sel.head(a.limit).to_json(orient="records")), "mean_missing_fraction_dev": miss,
                      "registry_matches": rr[:a.limit], "known_limitations": LIMITATIONS,
                      "note": "definitions come from the dataset-v2 metric dictionary and the production MetricRegistry export; verify against source before relying on a name"}, indent=1))


def cmd_init(a):
    bud = {k: v for k, v in (("max_hypotheses", a.max_hypotheses), ("max_total_tests", a.max_tests)) if v is not None}
    print(json.dumps(init_cycle(a.cycle_id, bud, a.prior), indent=1))


def cmd_register(a):
    ds = DevDataset()
    r = register(_jload(a.spec), ds)
    print(json.dumps({"registered": r["spec"]["hypothesis_id"], "reg_hash": r["reg_hash"], "accounting": r["search_budget_accounting"]}, indent=1))


def cmd_evaluate(a):
    print(json.dumps(_rnd(evaluate(a.hid, DevDataset(), a.reproduce)), indent=1))


def cmd_report(a):
    print(render_report())


def main(argv=None):
    p = argparse.ArgumentParser(prog="nifty_research")
    sp = p.add_subparsers(dest="cmd", required=True)
    sp.add_parser("inspect-dataset").set_defaults(f=cmd_inspect_dataset)
    m = sp.add_parser("inspect-metrics")
    m.add_argument("--search")
    m.add_argument("--column")
    m.add_argument("--registry", action="store_true")
    m.add_argument("--limit", type=int, default=20)
    m.set_defaults(f=cmd_inspect_metrics)
    i = sp.add_parser("init-cycle")
    i.add_argument("cycle_id")
    i.add_argument("--max-hypotheses", type=int)
    i.add_argument("--max-tests", type=int)
    i.add_argument("--prior", action="append", help="earlier ledger directory whose tests count toward cumulative BH")
    i.set_defaults(f=cmd_init)
    dg = sp.add_parser("diagnose")
    dg.add_argument("hid")
    dg.set_defaults(f=cmd_diagnose)
    rd = sp.add_parser("redundancy")
    rd.add_argument("items", nargs="+")
    rd.add_argument("--horizon-bars", type=int, default=3)
    rd.set_defaults(f=cmd_redundancy)
    r = sp.add_parser("register")
    r.add_argument("spec")
    r.set_defaults(f=cmd_register)
    e = sp.add_parser("evaluate")
    e.add_argument("hid")
    e.add_argument("--reproduce", action="store_true")
    e.set_defaults(f=cmd_evaluate)
    sp.add_parser("report").set_defaults(f=cmd_report)
    sp.add_parser("verify-ticks").set_defaults(f=cmd_verify_ticks)
    sp.add_parser("diagnose-ticks").set_defaults(f=cmd_diagnose_ticks)
    rt = sp.add_parser("register-tick")
    rt.add_argument("spec")
    rt.set_defaults(f=cmd_register_tick)
    et = sp.add_parser("evaluate-tick")
    et.add_argument("hid")
    et.add_argument("--reproduce", action="store_true")
    et.set_defaults(f=cmd_evaluate_tick)
    a = p.parse_args(argv)
    try:
        a.f(a)
        return 0
    except (PartitionError, RegistrationError, CausalityError) as ex:
        print(f"REFUSED: {type(ex).__name__}: {ex}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
