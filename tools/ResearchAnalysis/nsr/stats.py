"""Descriptive statistics helpers. Sessions are the resampling unit; overlapping rolling windows are never treated as independent."""
import numpy as np, pandas as pd

def wquantile(v, w, q):
    v = np.asarray(v, float); w = np.asarray(w, float)
    if len(v) == 0: return np.nan
    o = np.argsort(v, kind='mergesort'); v, w = v[o], w[o]
    c = (np.cumsum(w) - 0.5 * w) / w.sum()
    return float(np.interp(q, c, v))

def session_weights(sess):
    s = pd.Series(sess); n = s.map(s.value_counts()); return (1.0 / n).to_numpy()

def describe(x, sess, w=None):
    """x: values; sess: session labels; w: weights (None = observation weights)."""
    x = np.asarray(x, float); sess = np.asarray(sess)
    ok = np.isfinite(x); x, sess = x[ok], sess[ok]
    if w is None: w = np.ones(len(x))
    else: w = np.asarray(w, float)[ok]
    n = len(x)
    if n == 0: return {'n': 0, 'sessions': 0}
    a = np.abs(x); W = w.sum(); mean = float((w * x).sum() / W)
    med = wquantile(x, w, 0.5); sd = float(np.sqrt((w * (x - mean) ** 2).sum() / W))
    mad = wquantile(np.abs(x - med), w, 0.5)
    sk = float((w * (x - mean) ** 3).sum() / W / sd ** 3) if sd > 0 else np.nan
    pos = float(w[x > 0].sum() / W); neg = float(w[x < 0].sum() / W); zer = float(w[x == 0].sum() / W)
    out = {'n': n, 'sessions': int(len(set(sess))), 'min': float(x.min()), 'max': float(x.max()), 'mean': mean, 'median': med, 'std': sd, 'mad': mad,
           'skew': sk, 'pos_share': pos, 'neg_share': neg, 'zero_share': zer}
    for q in (25, 50, 75, 90, 95, 99): out[f'abs_q{q}'] = wquantile(a, w, q / 100)
    # asymmetry: upside versus downside magnitude (abs Q90 of positive values over abs Q90 of negative values)
    p = x[x > 0]; m = -x[x < 0]; wp = w[x > 0]; wm = w[x < 0]
    out['asym_q90_pos_over_neg'] = (wquantile(p, wp, 0.9) / wquantile(m, wm, 0.9)) if len(p) and len(m) and wquantile(m, wm, 0.9) > 0 else np.nan
    return out
