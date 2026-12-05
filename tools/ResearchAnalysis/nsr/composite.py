"""Phase 1 refinement: chronological calibration (global / partially pooled DTE), composite scores and the agreement measures.
Nothing here looks at prices, returns or outcomes. Missing stays missing: a composite is available only when every metric of its variant is valid (strict complete case)."""
import numpy as np, pandas as pd
from . import normalize as Nm
from .stats import session_weights, wquantile

CALIBRATION_VERSION = 'q90-tanh-session-weighted/1'
POOLING_RULE = 'ref = w*ref_bucket + (1-w)*ref_global, w = bucket sessions / all sessions in the calibration set (parameter free)'
GLOBAL_METRICS = ('f_price', 'f_enriched', 'f_ofi5', 'f_md5', 'o_activity', 'o_ofi5')
POOLED_METRICS = ('o_greek', 'o_md5')
BUCKETS = ('DTE0', 'DTE1', 'DTE2+')
CORE = ('f_price', 'f_enriched', 'f_ofi5', 'f_md5', 'o_greek', 'o_activity', 'o_ofi5', 'o_md5')
W_FUT = {'f_price': 1 / 3, 'f_enriched': 1 / 3, 'f_ofi5': 1 / 6, 'f_md5': 1 / 6}
W_OPT = {'o_greek': 1 / 3, 'o_activity': 1 / 3, 'o_ofi5': 1 / 6, 'o_md5': 1 / 6}
W_COMPOSITE = {**{k: v / 2 for k, v in W_FUT.items()}, **{k: v / 2 for k, v in W_OPT.items()}}
# Sensitivity without Activity Dir: the traded-flow family keeps its 1/3 share and is carried by Futures Enriched Dir alone; the other two families keep 1/3 each.
W_COMPOSITE_NO_ACTIVITY = {'f_price': 1 / 6, 'o_greek': 1 / 6, 'f_enriched': 1 / 3, 'f_ofi5': 1 / 12, 'f_md5': 1 / 12, 'o_ofi5': 1 / 12, 'o_md5': 1 / 12}
W_OPT_NO_ACTIVITY = {'o_greek': 1 / 2, 'o_ofi5': 1 / 4, 'o_md5': 1 / 4}   # standalone Options score: the two remaining families equal

def reference_q90(x, sessions, dte_of_session=None, bucket=None):
    """Session-weighted Q90 of |x|. None when fewer than MIN_NONZERO non-zero observations (the technical safeguard of normalize.calibrate)."""
    x = np.asarray(x, float); sessions = np.asarray(sessions)
    ok = np.isfinite(x); x, sessions = x[ok], sessions[ok]
    if len(x) == 0: return None
    cal = Nm.calibrate(x, session_weights(sessions))
    return None if cal is None else cal['q90']

def pooled_reference(x, sessions, buckets, bucket):
    """Partially pooled reference for one DTE bucket: returns (ref, ref_global, ref_bucket, weight, source). Falls back to the global reference, stated in `source`, when the bucket has no usable prior data."""
    x = np.asarray(x, float); sessions = np.asarray(sessions); buckets = np.asarray(buckets)
    g = reference_q90(x, sessions)
    if g is None: return None, None, None, 0.0, 'no_global_reference'
    m = buckets == bucket; n_all = len(set(sessions)); n_b = len(set(sessions[m]))
    rb = reference_q90(x[m], sessions[m]) if n_b else None
    if rb is None: return g, g, None, 0.0, 'global_no_bucket_reference'
    w = n_b / n_all
    return w * rb + (1 - w) * g, g, rb, w, 'pooled'

def squash(x, ref):
    x = np.asarray(x, float)
    if ref is None or not np.isfinite(ref) or ref <= 0: return np.full(x.shape, np.nan)
    return 100.0 * np.tanh(Nm.LN3 * x / ref)

def sequential_scores(d, calibration):
    """d: columns date, bar_seq, dte_bucket, x (one metric, one window; the metric's own strict sample). calibration 'global' | 'pooled'.
    A session is scored with references derived ONLY from chronologically earlier sessions; the first session is unavailable (NaN), never zero."""
    d = d.sort_values(['date', 'bar_seq']).reset_index(drop=True); sess = sorted(d.date.unique()); out = []
    for k, s in enumerate(sess):
        cur = d[d.date == s].copy(); prior = d[d.date.isin(sess[:k])]
        cur['n_prior_sessions'] = k
        if k == 0:
            cur['ref'] = np.nan; cur['ref_source'] = 'no_prior_sessions'; cur['S'] = np.nan; out.append(cur); continue
        if calibration == 'global':
            r = reference_q90(prior.x, prior.date); cur['ref'] = np.nan if r is None else r; cur['ref_source'] = 'global' if r is not None else 'no_global_reference'
        else:
            b = cur.dte_bucket.iloc[0]; r, g, rb, w, src = pooled_reference(prior.x.to_numpy(), prior.date.to_numpy(), prior.dte_bucket.to_numpy(), b)
            cur['ref'] = np.nan if r is None else r; cur['ref_source'] = src
        cur['S'] = squash(cur.x.to_numpy(), cur.ref.iloc[0] if np.isfinite(cur.ref.iloc[0]) else None); out.append(cur)
    return pd.concat(out, ignore_index=True)

def combine(S, weights):
    """S: DataFrame of metric scores (columns = metrics, NaN = missing). Returns C, Pressure, MagnitudeAgreement, SignConsensus; rows with any missing required metric are NaN (no renormalization)."""
    cols = list(weights); w = pd.Series(weights); M = S[cols]; ok = M.notna().all(axis=1)
    C = (M * w).sum(axis=1, min_count=len(cols)); P = (M.abs() * w).sum(axis=1, min_count=len(cols))
    sc = (np.sign(M) * w).sum(axis=1, min_count=len(cols)).abs() * 100.0
    ma = (100.0 * C.abs() / P).where(P > 0)
    out = pd.DataFrame({'C': C.where(ok), 'pressure': P.where(ok), 'magnitude_agreement': ma.where(ok), 'sign_consensus': sc.where(ok)}, index=S.index)
    return out

def futures_options_scores(S, w_fut=W_FUT, w_opt=W_OPT):
    f = (S[list(w_fut)] * pd.Series(w_fut)).sum(axis=1, min_count=len(w_fut)); o = (S[list(w_opt)] * pd.Series(w_opt)).sum(axis=1, min_count=len(w_opt))
    return f, o


# ---- nine-metric methodology (owner-approved 2026-12-05): Options Enriched Dir added; the Options traded-flow third is split equally between Enriched and Activity ----
METHODOLOGY_9 = 'market-state-composite-9m-v1'
CORE9 = ('f_price', 'f_enriched', 'f_ofi5', 'f_md5', 'o_greek', 'o_enriched', 'o_activity', 'o_ofi5', 'o_md5')
W_FUT9 = dict(W_FUT)
W_OPT9 = {'o_greek': 1 / 3, 'o_enriched': 1 / 6, 'o_activity': 1 / 6, 'o_ofi5': 1 / 6, 'o_md5': 1 / 6}
W_COMPOSITE9 = {**{k: v / 2 for k, v in W_FUT9.items()}, **{k: v / 2 for k, v in W_OPT9.items()}}
GLOBAL_METRICS9 = ('f_price', 'f_enriched', 'f_ofi5', 'f_md5', 'o_enriched', 'o_activity', 'o_ofi5')
POOLED_METRICS9 = ('o_greek', 'o_md5')
