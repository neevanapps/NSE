"""Phase 1 steps 8-9: composite-score architectures (not optimized) and offline chart prototypes. Sequential calibration, method A. Not trading evidence."""
import os, sys, numpy as np, pandas as pd
sys.path.insert(0, os.path.dirname(__file__))
import matplotlib; matplotlib.use('Agg')
import matplotlib.pyplot as plt, matplotlib.dates as mdates
from nsr import config as C, eligibility as E
from nsr.loader import load_research_dataset

W_FUT = {'f_price': 1 / 3, 'f_enriched': 1 / 3, 'f_ofi5': 1 / 6, 'f_md5': 1 / 6}
W_OPT = {'o_greek': 1 / 3, 'o_activity': 1 / 3, 'o_ofi5': 1 / 6, 'o_md5': 1 / 6}
W_FAM = {**{k: v / 2 for k, v in W_FUT.items()}, **{k: v / 2 for k, v in W_OPT.items()}}   # three family weights of 1/3 each, equal inside a family
W_EQ = {k: 1 / 8 for k in E.PRIMARY}

def build(sc, N, method='A_tanh_q90'):
    w = sc[(sc.window == N) & sc.metric.isin(E.PRIMARY)].pivot_table(index=['date', 'bar_seq'], columns='metric', values=method)
    w = w.dropna(subset=list(E.PRIMARY)).reset_index()
    S = w[list(E.PRIMARY)]
    out = w[['date', 'bar_seq']].copy()
    out['fut_score'] = sum(S[k] * v for k, v in W_FUT.items()); out['opt_score'] = sum(S[k] * v for k, v in W_OPT.items())
    out['composite_family_equal'] = sum(S[k] * v for k, v in W_FAM.items()); out['composite_metric_equal'] = sum(S[k] * v for k, v in W_EQ.items())
    out['pressure'] = sum(S[k].abs() * v for k, v in W_FAM.items())
    out['agreement'] = (sum(np.sign(S[k]) * v for k, v in W_FAM.items())).abs()
    for k in E.PRIMARY: out['s_' + k] = S[k]
    out['window'] = N; return out

def main():
    ds = load_research_dataset(C.DATASET, C.MASK, C.REGISTRY, C.MANIFEST_DEV)
    sc = pd.read_csv(C.OUT + '/scores_sequential_long.csv'); res = {N: build(sc, N) for N in C.CHART_WINDOWS}
    allc = pd.concat(res.values()); allc.to_csv(C.OUT + '/composite_scores_sequential_A.csv', index=False)
    rows = []
    for N, c in res.items():
        a, b = c.composite_family_equal, c.composite_metric_equal
        rows.append({'window': N, 'obs': len(c), 'sessions': c.date.nunique(), 'corr_family_vs_metric_equal': a.corr(b), 'sign_agreement_family_vs_metric_equal': float((np.sign(a) == np.sign(b)).mean()),
                     'mean_abs_diff': float((a - b).abs().mean()), 'p95_abs_diff': float((a - b).abs().quantile(.95)), 'share_abs_diff_gt_10': float(((a - b).abs() > 10).mean()),
                     'fut_vs_opt_corr': c.fut_score.corr(c.opt_score), 'fut_opt_sign_agreement': float((np.sign(c.fut_score) == np.sign(c.opt_score)).mean()),
                     'composite_abs_q50': a.abs().median(), 'composite_abs_q90': a.abs().quantile(.9), 'composite_abs_q99': a.abs().quantile(.99), 'sat_share_composite_abs_ge_95': float((a.abs() >= 95).mean()),
                     'pressure_q50': c.pressure.median(), 'pressure_q90': c.pressure.quantile(.9), 'agreement_q50': c.agreement.median(), 'agreement_q90': c.agreement.quantile(.9),
                     'corr_abs_composite_vs_agreement': a.abs().corr(c.agreement), 'corr_pressure_vs_abs_composite': c.pressure.corr(a.abs())})
    pd.DataFrame(rows).to_csv(C.OUT + '/composite_architecture_comparison.csv', index=False)
    # short-term versus persistent: align N=5/10/20 composites
    m = res[5][['date', 'bar_seq', 'composite_family_equal']].rename(columns={'composite_family_equal': 'c5'}).merge(res[10][['date', 'bar_seq', 'composite_family_equal']].rename(columns={'composite_family_equal': 'c10'}), on=['date', 'bar_seq']).merge(res[20][['date', 'bar_seq', 'composite_family_equal']].rename(columns={'composite_family_equal': 'c20'}), on=['date', 'bar_seq'])
    pers = {'aligned_obs': len(m), 'sign_agree_5_20': float((np.sign(m.c5) == np.sign(m.c20)).mean()), 'sign_agree_all_three': float(((np.sign(m.c5) == np.sign(m.c10)) & (np.sign(m.c10) == np.sign(m.c20))).mean()),
            'corr_5_20': m.c5.corr(m.c20), 'median_abs_divergence_5_minus_20': float((m.c5 - m.c20).abs().median()), 'p90_abs_divergence': float((m.c5 - m.c20).abs().quantile(.9))}
    ac = []
    for s, g in m.groupby('date'):
        g = g.sort_values('bar_seq'); ac.append({'c5': g.c5.autocorr(1) if len(g) > 5 else np.nan, 'c20': g.c20.autocorr(1) if len(g) > 5 else np.nan})
    pers['median_lag1_autocorr_c5'] = float(np.nanmedian([a['c5'] for a in ac])); pers['median_lag1_autocorr_c20'] = float(np.nanmedian([a['c20'] for a in ac]))
    pd.DataFrame([pers]).to_csv(C.OUT + '/composite_short_vs_persistent.csv', index=False)
    charts(ds, res)
    print('composite written')

def charts(ds, res):
    df = ds.df
    for date in ('2026-09-24', '2026-09-29', '2026-12-01'):
        bars = pd.read_csv(f'{C.DATASET}/days/{date}/nifty_{date}_bars_wide.csv', usecols=['bar_seq', 'end_ist', 'fut_close'])
        t = pd.to_datetime(bars.end_ist.str[:26], format='%Y-%m-%dT%H:%M:%S.%f', errors='coerce'); bars['t'] = t
        roll = pd.read_csv(f'{C.DATASET}/days/{date}/nifty_{date}_rolling_windows_v3.csv', usecols=['bar_seq', 'window_bars', 'end_ist'], dtype=str)
        roll['t'] = pd.to_datetime(roll.end_ist.str[:26], format='%Y-%m-%dT%H:%M:%S.%f', errors='coerce'); roll['bar_seq'] = roll.bar_seq.astype(int)
        tmap = bars.set_index('bar_seq').t
        fig, ax = plt.subplots(6, 1, figsize=(14, 17), sharex=True)
        ax[0].plot(bars.t, bars.fut_close, color='k', lw=1); ax[0].set_ylabel('NIFTY futures close'); ax[0].set_title(f'{date} (DTE bucket {df[df.date == date].dte_bucket.iloc[0]}): offline prototype, sequential calibration from earlier development sessions only. Descriptive, not trading evidence.', fontsize=10)
        n1 = df[(df.date == date) & (df.window_bars == 1)]; bad = n1[n1.integrity_eligible == 0].bar_seq.to_numpy()
        starts = {s: (tmap.get(s - 1, tmap.get(s)), tmap.get(s)) for s in bad}
        for s, (a, b) in starts.items():
            for x in ax: x.axvspan(a, b, color='tab:red', alpha=0.18, lw=0)
        def series(c, col):
            g = c[c.date == date].set_index('bar_seq')[col]; full = pd.Series(np.nan, index=tmap.index); full.loc[g.index] = g.values; return pd.Series(full.values, index=tmap.values)
        colors = {5: 'tab:blue', 10: 'tab:orange', 20: 'tab:green'}
        for N in C.CHART_WINDOWS: s = series(res[N], 'composite_family_equal'); ax[1].plot(s.index, s.values, color=colors[N], lw=1.1, label=f'{N} bars')
        ax[1].set_ylabel('Composite (family-equal)'); ax[1].legend(loc='upper right', ncol=3, fontsize=8)
        s = series(res[10], 'fut_score'); ax[2].plot(s.index, s.values, color='tab:blue', lw=1.1, label='Futures score'); s = series(res[10], 'opt_score'); ax[2].plot(s.index, s.values, color='tab:red', lw=1.1, label='Total Options score'); ax[2].set_ylabel('10 bars'); ax[2].legend(loc='upper right', fontsize=8)
        cm = plt.get_cmap('tab10')
        for i, k in enumerate(E.PRIMARY): s = series(res[10], 's_' + k); ax[3].plot(s.index, s.values, lw=0.9, color=cm(i), label=C.NAMES[k])
        ax[3].set_ylabel('Individual scores, 10 bars'); ax[3].legend(loc='upper right', ncol=4, fontsize=6)
        s = series(res[10], 'pressure'); ax[4].plot(s.index, s.values, color='tab:purple', lw=1.1); ax[4].set_ylim(0, 100); ax[4].set_ylabel('Pressure 0-100')
        s = series(res[10], 'agreement'); ax[5].plot(s.index, s.values, color='tab:brown', lw=1.1); ax[5].set_ylim(0, 1); ax[5].set_ylabel('Agreement 0-1 (not a probability)')
        for i in (1, 2, 3): ax[i].set_ylim(-100, 100); ax[i].axhline(0, color='grey', lw=0.6)
        ax[5].xaxis.set_major_formatter(mdates.DateFormatter('%H:%M')); fig.text(0.01, 0.005, 'Red bands: bars excluded by research eligibility mask v2 (receipt gaps, catch-up, after 15:30). Missing windows are gaps, never zeros; time axis is real market time.', fontsize=8)
        fig.tight_layout(rect=(0, 0.01, 1, 1)); fig.savefig(f'{C.OUT}/chart_{date}.png', dpi=110); plt.close(fig)

if __name__ == '__main__': main()
