"""Phase 1 steps 4-5: metric distributions and DTE sensitivity (descriptive; sessions are the resampling unit)."""
import os, sys, numpy as np, pandas as pd
sys.path.insert(0, os.path.dirname(__file__))
from nsr import config as C, eligibility as E
from nsr.loader import load_research_dataset
from nsr.stats import describe, session_weights, wquantile

def main():
    ds = load_research_dataset(C.DATASET, C.MASK, C.REGISTRY, C.MANIFEST_DEV)
    os.makedirs(C.OUT, exist_ok=True); df = ds.df
    g_rows, sw_rows, ses_rows, dte_rows, sens_rows, tail_rows, miss_rows = [], [], [], [], [], [], []
    for mk in E.METRICS:
        x_all = ds.score_input(mk)
        for N in C.WINDOWS:
            win = df.window_bars == N
            core = win & (df.integrity_eligible == 1)
            miss_rows.append({'metric': mk, 'window': N, 'structural': int((win & (df.structural == 1)).sum()), 'integrity_eligible': int(core.sum()),
                              'value_missing_in_integrity_eligible': int((core & x_all.isna()).sum()), 'constituents_unsupported': int((core & (df['sup_' + mk] == 0)).sum()),
                              'lump_bars_removed': int((core & (df['sup_' + mk] == 1) & x_all.notna() & (df.lump_free == 0)).sum()), 'primary_sample_n': int((win & ds.sample(mk, True)).sum())})
            for label, strict, excl in (('primary', True, ()), ('broad_with_lumps', False, ()), ('excl_2026-12-01', True, ('2026-12-01',)), ('excl_event_dominated', True, C.EVENT_DOMINATED), ('only_event_dominated', True, 'ONLY'), ('only_2026-12-01', True, 'ONLY1')):
                m = win & ds.sample(mk, strict)
                if excl == 'ONLY': m &= df.date.isin(C.EVENT_DOMINATED)
                elif excl == 'ONLY1': m &= df.date == '2026-12-01'
                elif excl: m &= ~df.date.isin(excl)
                x, s = x_all[m].to_numpy(), df.date[m].to_numpy()
                row = {'metric': mk, 'window': N, 'sample': label, 'weighting': 'observation', **describe(x, s)}
                sens_rows.append(row)
                if label == 'primary':
                    g_rows.append(row)
                    sw_rows.append({'metric': mk, 'window': N, 'sample': label, 'weighting': 'session', **describe(x, s, session_weights(s))})
                    d = df[m].assign(x=x)
                    for ses, gg in d.groupby('date'):
                        r = describe(gg.x.to_numpy(), gg.date.to_numpy()); r.update(metric=mk, window=N, date=ses, dte_bucket=gg.dte_bucket.iloc[0]); ses_rows.append(r)
                    for b, gg in d.groupby('dte_bucket'):
                        r = describe(gg.x.to_numpy(), gg.date.to_numpy()); r2 = describe(gg.x.to_numpy(), gg.date.to_numpy(), session_weights(gg.date.to_numpy()))
                        dte_rows.append({'metric': mk, 'window': N, 'dte_bucket': b, 'weighting': 'observation', **r}); dte_rows.append({'metric': mk, 'window': N, 'dte_bucket': b, 'weighting': 'session', **r2})
                    if len(d) > 0:
                        q99 = d.x.abs().quantile(0.99); t = d[d.x.abs() >= q99]
                        cnt = t.date.value_counts()
                        for i, (_, rr) in enumerate(t.reindex(t.x.abs().sort_values(ascending=False).index).head(5).iterrows()):
                            tail_rows.append({'metric': mk, 'window': N, 'rank': i + 1, 'date': rr.date, 'bar_seq': int(rr.bar_seq), 'value': rr.x, 'dte_bucket': rr.dte_bucket,
                                              'tail_obs_total_abs_ge_q99': len(t), 'tail_sessions': ';'.join(f'{k}:{v}' for k, v in cnt.items())})
    pd.DataFrame(g_rows).to_csv(C.OUT + '/dist_global_observation_weighted.csv', index=False)
    pd.DataFrame(sw_rows).to_csv(C.OUT + '/dist_global_session_weighted.csv', index=False)
    pd.DataFrame(ses_rows).to_csv(C.OUT + '/dist_per_session.csv', index=False)
    pd.DataFrame(dte_rows).to_csv(C.OUT + '/dist_by_dte.csv', index=False)
    pd.DataFrame(sens_rows).to_csv(C.OUT + '/dist_sensitivity_samples.csv', index=False)
    pd.DataFrame(tail_rows).to_csv(C.OUT + '/dist_tail_observations.csv', index=False)
    pd.DataFrame(miss_rows).to_csv(C.OUT + '/dist_missing_counts.csv', index=False)
    print('distributions written')
    dte_sensitivity(ds)

def dte_sensitivity(ds):
    """Same raw magnitude, different meaning? A common calibration, B DTE-specific, C partially pooled (weight = bucket sessions / all sessions, parameter free).
    Reference magnitude = session-weighted abs Q90. Leave-one-session-out is a descriptive stability check, not out-of-sample evidence."""
    df = ds.df; rows, loso_rows = [], []
    sessions = sorted(df.date.unique()); nS = len(sessions)
    bucket_of = df.groupby('date').dte_bucket.first().to_dict()
    for mk in E.METRICS:
        x_all = ds.score_input(mk)
        for N in C.WINDOWS:
            m = (df.window_bars == N) & ds.sample(mk, True)
            d = df[m].assign(x=x_all[m]); d['ax'] = d.x.abs()
            if d.empty: continue
            def q90(sub):
                return wquantile(sub.ax.to_numpy(), session_weights(sub.date.to_numpy()), 0.9) if len(sub) else np.nan
            ref_g = q90(d)
            per_ses = {s: wquantile(g.ax.to_numpy(), np.ones(len(g)), 0.9) for s, g in d.groupby('date')}
            for b in ('DTE0', 'DTE1', 'DTE2+'):
                sub = d[d.dte_bucket == b]; ns = sub.date.nunique()
                if ns == 0: continue
                ref_b = q90(sub); w = ns / nS; ref_c = w * ref_b + (1 - w) * ref_g
                vals = [per_ses[s] for s in sub.date.unique()]
                share_le_global = float((sub.ax <= ref_g).mean())
                # leave-one-session-out references, evaluated for the held-out session
                devA, devB, devC = [], [], []
                for s in sub.date.unique():
                    rest = d[d.date != s]; rg = q90(rest); rb = q90(rest[rest.dte_bucket == b]); held = per_ses[s]
                    wb = (rest[rest.dte_bucket == b].date.nunique()) / (nS - 1)
                    rc = wb * rb + (1 - wb) * rg if np.isfinite(rb) else rg
                    devA.append(held / rg if rg > 0 else np.nan); devB.append(held / rb if np.isfinite(rb) and rb > 0 else np.nan); devC.append(held / rc if rc > 0 else np.nan)
                    loso_rows.append({'metric': mk, 'window': N, 'dte_bucket': b, 'held_out': s, 'held_out_q90abs': held, 'ref_A_common': rg, 'ref_B_dte': rb, 'ref_C_pooled': rc})
                rows.append({'metric': mk, 'scope': E.METRICS[mk][2], 'window': N, 'dte_bucket': b, 'sessions': ns, 'obs': len(sub), 'ref_global_q90abs': ref_g, 'ref_dte_q90abs': ref_b, 'ref_pooled_q90abs': ref_c,
                             'dte_over_global': ref_b / ref_g if ref_g > 0 else np.nan, 'session_q90_min': min(vals), 'session_q90_max': max(vals), 'session_q90_cv': (np.std(vals) / np.mean(vals)) if np.mean(vals) > 0 else np.nan,
                             'share_of_bucket_obs_below_global_ref': share_le_global,
                             'loso_heldout_over_ref_A_median': np.nanmedian(devA), 'loso_heldout_over_ref_B_median': np.nanmedian(devB), 'loso_heldout_over_ref_C_median': np.nanmedian(devC),
                             'loso_abs_log_dev_A': np.nanmedian(np.abs(np.log(devA))), 'loso_abs_log_dev_B': np.nanmedian(np.abs(np.log(devB))), 'loso_abs_log_dev_C': np.nanmedian(np.abs(np.log(devC)))})
    pd.DataFrame(rows).to_csv(C.OUT + '/dte_sensitivity.csv', index=False); pd.DataFrame(loso_rows).to_csv(C.OUT + '/dte_loso_references.csv', index=False)
    print('dte sensitivity written')

if __name__ == '__main__': main()
