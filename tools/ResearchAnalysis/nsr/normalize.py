"""Three zero-preserving, sign-preserving normalizations. Missing stays missing (NaN); an invalid calibration reference gives NaN, never 0 and never a silent fallback."""
import numpy as np
LN3 = 1.09861228866811  # tanh(LN3 * 1) = 0.8: the Q90 of |x| maps to 80
MIN_NONZERO = 30         # technical safeguard for rank / quantile stability (not tuned)

def calibrate(x, w=None):
    """Calibration from PRIOR observations only. Returns dict with weighted abs quantiles and the weighted empirical abs distribution, or None if unusable."""
    x = np.asarray(x, float); x = x[np.isfinite(x)]
    if w is None: w = np.ones(len(x))
    else: w = np.asarray(w, float)[:len(x)] if len(w) != len(x) else np.asarray(w, float)
    a = np.abs(x)
    if (a > 0).sum() < MIN_NONZERO: return None
    o = np.argsort(a, kind='mergesort'); a, w = a[o], w[o]
    cw = np.cumsum(w); W = cw[-1]
    def q(p):
        c = (cw - 0.5 * w) / W; return float(np.interp(p, c, a))
    return {'a': a, 'w': w, 'cw': cw, 'W': W, 'q90': q(0.90), 'q95': q(0.95)}

def method_a(x, cal):
    """S = 100 * tanh(ln3 * x / Q90(|x|))."""
    x = np.asarray(x, float)
    if cal is None or not np.isfinite(cal['q90']) or cal['q90'] <= 0: return np.full(x.shape, np.nan)
    return 100.0 * np.tanh(LN3 * x / cal['q90'])

def method_b(x, cal):
    """Signed empirical percentile: S = sign(x) * 100 * F(|x|), F = weighted mid-rank ECDF of prior |x| (ties share the mid rank, the zero mass counts inside F); an actual zero maps to 0."""
    x = np.asarray(x, float)
    if cal is None: return np.full(x.shape, np.nan)
    a = np.abs(x); lo = np.searchsorted(cal['a'], a, side='left'); hi = np.searchsorted(cal['a'], a, side='right')
    cwx = np.concatenate([[0.0], cal['cw']])
    F = (cwx[lo] + 0.5 * (cwx[hi] - cwx[lo])) / cal['W']
    s = np.sign(x) * 100.0 * F
    s = np.where(x == 0, 0.0, s)
    return np.where(np.isfinite(x), s, np.nan)

def method_c(x, cal):
    """Clipped linear: S = clip(100 * x / Q95(|x|), -100, 100)."""
    x = np.asarray(x, float)
    if cal is None or not np.isfinite(cal['q95']) or cal['q95'] <= 0: return np.full(x.shape, np.nan)
    return np.clip(100.0 * x / cal['q95'], -100.0, 100.0)

METHODS = {'A_tanh_q90': method_a, 'B_signed_percentile': method_b, 'C_clipped_linear_q95': method_c}
