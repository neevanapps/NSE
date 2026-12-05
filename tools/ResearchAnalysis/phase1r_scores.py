"""Phase 1 refinement (items 4-6): refined baseline and targeted variant comparisons. Chronological calibration, mandatory eligibility masks, strict complete case.
Variants (all labelled; nothing selected against returns):
  baseline          raw MicroDev sign (production raw), global calibration for 6 metrics, partially pooled DTE calibration for Greek Delta and Options MicroDev5, 8 metrics
  inverted_md       as baseline but f_md5 and o_md5 in the Dashboard display (inverted) convention (the Phase 1 convention)
  all_global        as baseline but common (global) calibration for every metric
  no_activity       baseline scores, Activity Dir excluded; traded-flow family (1/3) carried by Futures Enriched Dir alone
  tob_md5           as baseline but Options MicroDev5 Dir replaced by its dimensionless TOB5 form (research variant, not adopted)
  inverted_global   sign-only reproduction of Phase 1 (display convention, global calibration everywhere); equals the Phase 1 composite exactly
Not trading evidence."""
import os, sys, json, numpy as np, pandas as pd
sys.path.insert(0, os.path.dirname(__file__))
from nsr import config as C, eligibility as E, composite as K
from nsr.loader import load_research_dataset

WINDOWS = (5, 10, 20)

def metric_input(ds, mk, N, conv):
    df = ds.df; m = (df.window_bars == N) & ds.sample(mk, True, conv)
    d = df[m][['date', 'bar_seq', 'dte_bucket']].copy(); d['x'] = ds.score_input(mk, conv)[m]; return d

def score_table(ds, N):
    """Every (metric, convention, calibration) combination that a variant needs, scored chronologically."""
    need = {}
    for mk in K.CORE:
        for conv in ('raw', 'display'):
            if conv == 'display' and mk not in E.DISPLAY_INVERTED: continue
            for cal in ('global', 'pooled'):
                need[(mk, conv, cal)] = None
    need[('o_md5_tob', 'raw', 'pooled')] = None; need[('o_md5_tob', 'raw', 'global')] = None
    out = {}
    for (mk, conv, cal) in need:
        d = metric_input(ds, mk, N, conv)
        if d.empty: continue
        r = K.sequential_scores(d, cal); r['metric'] = mk; r['convention'] = conv; r['calibration'] = cal; r['window'] = N; out[(mk, conv, cal)] = r
    return out

def variant_defs():
    base = {mk: ('raw', 'pooled' if mk in K.POOLED_METRICS else 'global') for mk in K.CORE}
    v = {'baseline': (dict(base), K.W_COMPOSITE)}
    inv = dict(base); inv['f_md5'] = ('display', 'global'); inv['o_md5'] = ('display', 'pooled'); v['inverted_md'] = (inv, K.W_COMPOSITE)
    v['all_global'] = ({mk: ('raw', 'global') for mk in K.CORE}, K.W_COMPOSITE)
    v['no_activity'] = ({mk: base[mk] for mk in K.W_COMPOSITE_NO_ACTIVITY}, K.W_COMPOSITE_NO_ACTIVITY)
    tob = dict(base); tob['o_md5'] = ('raw', 'pooled'); v['tob_md5'] = (tob, K.W_COMPOSITE)
    v['inverted_global'] = ({mk: ('display' if mk in E.DISPLAY_INVERTED else 'raw', 'global') for mk in K.CORE}, K.W_COMPOSITE)
    return v

def build_variant(tab, spec, weights, N, name):
    sel = {}
    for mk, (conv, cal) in spec.items():
        key = ('o_md5_tob' if (name == 'tob_md5' and mk == 'o_md5') else mk, conv, cal)
        t = tab[key]; sel[mk] = t.set_index(['date', 'bar_seq']).S
    S = pd.DataFrame(sel)   # outer join on (date, bar_seq): missing stays NaN
    comb = K.combine(S, weights)
    wf = {k: v for k, v in K.W_FUT.items() if k in S.columns}; wo = K.W_OPT_NO_ACTIVITY if name == 'no_activity' else K.W_OPT
    f = (S[list(K.W_FUT)] * pd.Series(K.W_FUT)).sum(axis=1, min_count=4); o = (S[list(wo)] * pd.Series(wo)).sum(axis=1, min_count=len(wo))
    res = pd.concat([S.add_prefix('s_'), comb], axis=1); res['fut_score'] = f; res['opt_score'] = o; res['variant'] = name; res['window'] = N
    return res.reset_index()

def describe_variant(r, name, N):
    v = r[r.C.notna()].sort_values(['date', 'bar_seq']); c = v.C
    prev = v.groupby('date').bar_seq.shift(1); cons = v[(v.bar_seq - prev) == 1].copy(); cons['pc'] = v.groupby('date').C.shift(1)[cons.index]
    both = cons[(cons.C != 0) & (cons.pc != 0)]
    s_cols = [x for x in v.columns if x.startswith('s_')]
    return {'variant': name, 'window': N, 'valid_obs': len(v), 'sessions': v.date.nunique(), 'abs_C_q50': c.abs().quantile(.5), 'abs_C_q90': c.abs().quantile(.9), 'abs_C_q99': c.abs().quantile(.99),
            'C_min': c.min(), 'C_max': c.max(), 'share_abs_C_ge_95': float((c.abs() >= 95).mean()), 'max_metric_share_abs_S_ge_95': float(max((v[k].abs() >= 95).mean() for k in s_cols)),
            'sign_change_freq_consecutive': float((np.sign(both.C) != np.sign(both.pc)).mean()) if len(both) else np.nan, 'consecutive_pairs': len(both),
            'pressure_q50': v.pressure.quantile(.5), 'pressure_q90': v.pressure.quantile(.9), 'magnitude_agreement_q50': v.magnitude_agreement.quantile(.5), 'magnitude_agreement_q90': v.magnitude_agreement.quantile(.9),
            'magnitude_agreement_unavailable_zero_pressure': int(v.magnitude_agreement.isna().sum()), 'sign_consensus_q50': v.sign_consensus.quantile(.5), 'sign_consensus_q90': v.sign_consensus.quantile(.9)}

def compare(a, b, na, nb, N):
    j = a[['date', 'bar_seq', 'C']].merge(b[['date', 'bar_seq', 'C']], on=['date', 'bar_seq'], suffixes=('_a', '_b')).dropna()
    nz = j[(j.C_a != 0) & (j.C_b != 0)]; d = (j.C_a - j.C_b).abs()
    return {'reference': na, 'variant': nb, 'window': N, 'aligned_obs': len(j), 'ref_valid': int(a.C.notna().sum()), 'variant_valid': int(b.C.notna().sum()), 'corr': j.C_a.corr(j.C_b), 'mean_abs_diff': d.mean(), 'p95_abs_diff': d.quantile(.95), 'max_abs_diff': d.max(),
            'directional_disagreement': float((np.sign(nz.C_a) != np.sign(nz.C_b)).mean()) if len(nz) else np.nan, 'directional_disagreement_incl_zero': float((np.sign(j.C_a) != np.sign(j.C_b)).mean()) if len(j) else np.nan}

def main():
    os.makedirs(C.OUT_R, exist_ok=True); ds = load_research_dataset(C.DATASET, C.MASK, C.REGISTRY, C.MANIFEST_DEV); defs = variant_defs()
    comp, summ, cmp_rows, metric_frames = [], [], [], []
    for N in WINDOWS:
        tab = score_table(ds, N)
        metric_frames += [t for t in tab.values()]
        res = {name: build_variant(tab, spec, w, N, name) for name, (spec, w) in defs.items()}
        comp += list(res.values())
        for name, r in res.items(): summ.append(describe_variant(r, name, N))
        for nb in ('inverted_md', 'all_global', 'no_activity', 'tob_md5'): cmp_rows.append(compare(res['baseline'], res[nb], 'baseline', nb, N))
        cmp_rows.append(compare(res['all_global'], res['inverted_global'], 'all_global(raw)', 'inverted_global(display)', N))
    allc = pd.concat(comp, ignore_index=True); allc.to_csv(C.OUT_R + '/composite_variants_long.csv', index=False)
    pd.DataFrame(summ).to_csv(C.OUT_R + '/variant_summary.csv', index=False); pd.DataFrame(cmp_rows).to_csv(C.OUT_R + '/variant_comparison.csv', index=False)
    cols = ['date', 'bar_seq', 'window', 'metric', 'convention', 'calibration', 'dte_bucket', 'n_prior_sessions', 'ref', 'ref_source', 'x', 'S']
    pd.concat(metric_frames, ignore_index=True)[cols].to_csv(C.OUT_R + '/metric_scores_sequential_long.csv', index=False)
    # exact reproduction of the Phase 1 composite (family-equal, display convention, global calibration)
    p1 = pd.read_csv(C.OUT + '/composite_scores_sequential_A.csv')
    rep = []
    for N in WINDOWS:
        a = allc[(allc.variant == 'inverted_global') & (allc.window == N) & allc.C.notna()][['date', 'bar_seq', 'C']]; b = p1[p1.window == N][['date', 'bar_seq', 'composite_family_equal']]
        j = a.merge(b, on=['date', 'bar_seq'], how='outer', indicator=True)
        rep.append({'window': N, 'refinement_obs': len(a), 'phase1_obs': len(b), 'matched': int((j._merge == 'both').sum()), 'max_abs_diff': float((j.C - j.composite_family_equal).abs().max())})
    pd.DataFrame(rep).to_csv(C.OUT_R + '/phase1_reproduction_check.csv', index=False)
    print(pd.DataFrame(rep).to_string()); print(pd.DataFrame(summ).round(3).to_string()); print(pd.DataFrame(cmp_rows).round(4).to_string())

if __name__ == '__main__': main()
