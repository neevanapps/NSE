"""Phase 1 refinement: (a) pooled-versus-global calibration detail, (b) Options MicroDev5 premium-invariant (TOB5) comparison, (c) valid counts per session and variant. Descriptive only."""
import os, sys, numpy as np, pandas as pd
sys.path.insert(0, os.path.dirname(__file__))
from scipy.stats import spearmanr
from nsr import config as C, eligibility as E, composite as K
from nsr.loader import load_research_dataset
from nsr.stats import session_weights, wquantile

def main():
    ds = load_research_dataset(C.DATASET, C.MASK, C.REGISTRY, C.MANIFEST_DEV); df = ds.df
    ms = pd.read_csv(C.OUT_R + '/metric_scores_sequential_long.csv'); comp = pd.read_csv(C.OUT_R + '/composite_variants_long.csv')
    # (a) pooled vs global, raw convention, for the two pooled metrics
    rows = []
    for mk in K.POOLED_METRICS:
        for N in (5, 10, 20):
            g = ms[(ms.metric == mk) & (ms.convention == 'raw') & (ms.calibration == 'global') & (ms.window == N) & ms.S.notna()][['date', 'bar_seq', 'dte_bucket', 'x', 'S', 'ref']]
            p = ms[(ms.metric == mk) & (ms.convention == 'raw') & (ms.calibration == 'pooled') & (ms.window == N) & ms.S.notna()][['date', 'bar_seq', 'S', 'ref', 'ref_source']]
            j = g.merge(p, on=['date', 'bar_seq'], suffixes=('_global', '_pooled'))
            for b in ('ALL',) + K.BUCKETS:
                t = j if b == 'ALL' else j[j.dte_bucket == b]
                if t.empty: continue
                rows.append({'metric': mk, 'window': N, 'dte_bucket': b, 'obs': len(t), 'sessions': t.date.nunique(), 'median_ref_pooled_over_global': float((t.ref_pooled / t.ref_global).median()),
                             'median_abs_S_global': t.S_global.abs().median(), 'median_abs_S_pooled': t.S_pooled.abs().median(), 'share_abs_S_ge_95_global': float((t.S_global.abs() >= 95).mean()), 'share_abs_S_ge_95_pooled': float((t.S_pooled.abs() >= 95).mean()),
                             'mean_abs_S_diff': float((t.S_global - t.S_pooled).abs().mean()), 'sign_disagreement': float((np.sign(t.S_global) != np.sign(t.S_pooled)).mean()), 'share_pooled_ref_source_global_fallback': float((t.ref_source != 'pooled').mean())})
    pd.DataFrame(rows).to_csv(C.OUT_R + '/pooled_vs_global_detail.csv', index=False)
    # (b) Options MicroDev5: raw (price units, spread x TOB5) versus TOB5 form (dimensionless)
    rows = []
    for N in (5, 10, 20):
        m = (df.window_bars == N) & ds.sample('o_md5', True, 'raw'); d = df[m].assign(raw=ds.score_input('o_md5', 'raw')[m], tob=ds.score_input('o_md5_tob', 'raw')[m])
        d = d[d.raw.notna() & d.tob.notna()]
        for b in ('ALL',) + K.BUCKETS:
            t = d if b == 'ALL' else d[d.dte_bucket == b]
            if t.empty: continue
            sw = session_weights(t.date.to_numpy())
            rows.append({'window': N, 'dte_bucket': b, 'obs': len(t), 'sessions': t.date.nunique(), 'spearman_raw_vs_tob': spearmanr(t.raw, t.tob)[0], 'sign_agreement': float((np.sign(t.raw) == np.sign(t.tob)).mean()),
                         'q90abs_raw_session_weighted': wquantile(t.raw.abs().to_numpy(), sw, .9), 'q90abs_tob_session_weighted': wquantile(t.tob.abs().to_numpy(), sw, .9)})
    r = pd.DataFrame(rows)
    for N in (5, 10, 20):
        a = r[(r.window == N) & (r.dte_bucket == 'ALL')].iloc[0]
        r.loc[(r.window == N), 'bucket_q90_over_all_raw'] = r[(r.window == N)].q90abs_raw_session_weighted / a.q90abs_raw_session_weighted
        r.loc[(r.window == N), 'bucket_q90_over_all_tob'] = r[(r.window == N)].q90abs_tob_session_weighted / a.q90abs_tob_session_weighted
    r.to_csv(C.OUT_R + '/options_md5_tob_variant.csv', index=False)
    # (c) valid composite counts per session and variant
    v = comp[comp.C.notna()].groupby(['variant', 'window', 'date']).size().rename('valid_obs').reset_index().pivot_table(index=['variant', 'window'], columns='date', values='valid_obs', fill_value=0).reset_index()
    v.to_csv(C.OUT_R + '/valid_counts_per_session.csv', index=False)
    print(pd.DataFrame(rows).round(3).to_string()); print(pd.read_csv(C.OUT_R + '/pooled_vs_global_detail.csv').round(3).to_string())

if __name__ == '__main__': main()
