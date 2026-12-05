"""Phase 1 step 7: compare three normalizations with SEQUENTIAL calibration (a session is scored only with sessions chronologically before it).
Nothing here uses prices, returns or P&L. Session 1 has no history and is unavailable (never zero-filled)."""
import os, sys, numpy as np, pandas as pd
sys.path.insert(0, os.path.dirname(__file__))
from nsr import config as C, eligibility as E, normalize as Nm
from nsr.loader import load_research_dataset
from nsr.stats import session_weights

def sequential_scores(ds, mk, N):
    df = ds.df; m = (df.window_bars == N) & ds.sample(mk, True)
    d = df[m][['date', 'bar_seq', 'dte_bucket']].copy(); d['x'] = ds.score_input(mk)[m]
    d = d.sort_values(['date', 'bar_seq']); sess = sorted(d.date.unique())
    out = []
    for k, s in enumerate(sess):
        cur = d[d.date == s].copy(); prior = d[d.date.isin(sess[:k])]
        cal = Nm.calibrate(prior.x.to_numpy(), session_weights(prior.date.to_numpy())) if len(prior) else None
        cur['n_prior_sessions'] = k; cur['ref_q90'] = cal['q90'] if cal else np.nan
        for name, f in Nm.METHODS.items(): cur[name] = f(cur.x.to_numpy(), cal)
        out.append(cur)
    r = pd.concat(out); r['metric'] = mk; r['window'] = N; return r

def main():
    ds = load_research_dataset(C.DATASET, C.MASK, C.REGISTRY, C.MANIFEST_DEV); os.makedirs(C.OUT, exist_ok=True)
    frames, rows = [], []
    for N in C.CHART_WINDOWS:
        for mk in E.METRICS:
            r = sequential_scores(ds, mk, N); frames.append(r)
            sc = r[r['A_tanh_q90'].notna()]
            if sc.empty: continue
            nxt = r.assign(prev=r.groupby('date').bar_seq.shift(1))
            for name in Nm.METHODS:
                s = sc[name].abs(); ses = sc.groupby('date')[name].apply(lambda v: v.abs().median()); sat = sc.groupby('date')[name].apply(lambda v: (v.abs() >= 95).mean())
                top = sc[sc.x.abs() >= sc.x.abs().quantile(0.99)]
                dd = sc.assign(a=sc[name].abs()); med_all = dd.a.median(); by_b = dd.groupby('dte_bucket').a.median()
                dm = dd[dd.date.isin(C.EVENT_DOMINATED)].a.median(); do = dd[~dd.date.isin(C.EVENT_DOMINATED)].a.median()
                # local gain: change in score for a raw change of 5% of the calibration Q90
                delta = 0.05 * sc.ref_q90.to_numpy(); xs = sc.x.to_numpy()
                # per-row calibration is not stored; re-apply with each session's calibration for the shifted value
                gains = []
                for s_, g in sc.groupby('date'):
                    prior = r[r.date < s_]
                    cal = Nm.calibrate(prior.x.to_numpy(), session_weights(prior.date.to_numpy()))
                    f = Nm.METHODS[name]; dl = 0.05 * cal['q90']; gains.append(np.abs(f(g.x.to_numpy() + dl, cal) - f(g.x.to_numpy(), cal)))
                gain = np.concatenate(gains)
                piv = sc[['date', 'bar_seq', 'x', name]].merge(sc[['date', 'bar_seq', 'x', name]].assign(bar_seq=lambda t: t.bar_seq + 1), on=['date', 'bar_seq'], suffixes=('', '_p'))
                dx = piv.x - piv.x_p; dS = piv[name] - piv[name + '_p']; big = dx.abs() > 0.05 * sc.ref_q90.median()
                res = float(((np.sign(dS[big]) == np.sign(dx[big])) & (dS[big] != 0)).mean()) if big.any() else np.nan
                rows.append({'window': N, 'metric': mk, 'method': name, 'scored_obs': len(sc), 'sessions_scored': sc.date.nunique(),
                             'sat_share_abs_ge_95': float((s >= 95).mean()), 'exact_clip_share': float((s >= 100 - 1e-9).mean()),
                             'abs_q50': s.quantile(.5), 'abs_q75': s.quantile(.75), 'abs_q90': s.quantile(.9), 'abs_q95': s.quantile(.95), 'abs_q99': s.quantile(.99),
                             'local_gain_median_5pct_q90': float(np.median(gain)), 'session_median_abs_std': float(ses.std()), 'session_sat_share_min': float(sat.min()), 'session_sat_share_max': float(sat.max()),
                             'top1pct_raw_mean_abs_score': float(top[name].abs().mean()), 'top1pct_raw_sat_share': float((top[name].abs() >= 95).mean()),
                             'event_dominated_over_other_median_abs': dm / do if do > 0 else np.nan, 'dte_max_relative_median_dev': float(((by_b - med_all).abs() / med_all).max()) if med_all > 0 else np.nan,
                             'direction_change_resolution': res})
    allsc = pd.concat(frames); allsc.to_csv(C.OUT + '/scores_sequential_long.csv', index=False)
    pd.DataFrame(rows).to_csv(C.OUT + '/normalization_comparison.csv', index=False); print('normalization written', len(rows))

if __name__ == '__main__': main()
