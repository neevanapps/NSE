"""Refined baseline charts and targeted comparison charts for three development sessions. Offline, fixed +-100 axis, real market time, gaps where a window is invalid. Descriptive only, not trading evidence."""
import os, sys, numpy as np, pandas as pd
sys.path.insert(0, os.path.dirname(__file__))
import matplotlib; matplotlib.use('Agg')
import matplotlib.pyplot as plt, matplotlib.dates as mdates
from nsr import config as C, composite as K
from nsr.loader import load_research_dataset

DATES = ('2026-09-24', '2026-09-29', '2026-12-01')
COL = {5: '#2a6fbb', 10: '#e07b00', 20: '#2e8b57'}
NAME = {'f_price': 'Fut Price Dir', 'f_enriched': 'Fut Enriched Dir', 'f_ofi5': 'Fut OFI5', 'f_md5': 'Fut MicroDev5', 'o_greek': 'Opt Greek Delta Dir', 'o_activity': 'Opt Activity Dir', 'o_ofi5': 'Opt OFI5 Dir', 'o_md5': 'Opt MicroDev5 Dir'}

def timeline(date):
    b = pd.read_csv(f'{C.DATASET}/days/{date}/nifty_{date}_bars_wide.csv', usecols=['bar_seq', 'end_ist', 'fut_close'])
    b['t'] = pd.to_datetime(b.end_ist.str[:26], format='%Y-%m-%dT%H:%M:%S.%f', errors='coerce'); return b

def series(comp, variant, N, date, col, tmap):
    g = comp[(comp.variant == variant) & (comp.window == N) & (comp.date == date)].set_index('bar_seq')[col]
    full = pd.Series(np.nan, index=tmap.index); full.loc[g.index.intersection(full.index)] = g.reindex(g.index.intersection(full.index)).values
    return pd.Series(full.values, index=tmap.values)   # NaN stays a gap in the line

def bands(ax_list, ds, date, tmap):
    n1 = ds.df[(ds.df.date == date) & (ds.df.window_bars == 1)]; bad = n1[n1.integrity_eligible == 0].bar_seq.to_numpy()
    for s in bad:
        a, b = tmap.get(s - 1, tmap.get(s)), tmap.get(s)
        for x in ax_list: x.axvspan(a, b, color='tab:red', alpha=0.15, lw=0)

def main():
    ds = load_research_dataset(C.DATASET, C.MASK, C.REGISTRY, C.MANIFEST_DEV); comp = pd.read_csv(C.OUT_R + '/composite_variants_long.csv')
    for date in DATES:
        b = timeline(date); tmap = b.set_index('bar_seq').t; bucket = ds.df[ds.df.date == date].dte_bucket.iloc[0]
        fig, ax = plt.subplots(6, 1, figsize=(14, 17), sharex=True)
        ax[0].plot(b.t, b.fut_close, color='k', lw=1); ax[0].set_ylabel('NIFTY futures close')
        ax[0].set_title(f'{date} ({bucket}) refined baseline: raw MicroDev sign, global + partially pooled DTE calibration, chronological. Offline research prototype, not trading evidence.', fontsize=10)
        for N in (5, 10, 20): s = series(comp, 'baseline', N, date, 'C', tmap); ax[1].plot(s.index, s.values, color=COL[N], lw=1.1, label=f'{N} bars')
        ax[1].set_ylabel('Composite C'); ax[1].legend(loc='upper right', ncol=3, fontsize=8)
        s = series(comp, 'baseline', 10, date, 'fut_score', tmap); ax[2].plot(s.index, s.values, color='tab:blue', lw=1.1, label='Futures score')
        s = series(comp, 'baseline', 10, date, 'opt_score', tmap); ax[2].plot(s.index, s.values, color='tab:red', lw=1.1, label='Total Options score'); ax[2].set_ylabel('10 bars'); ax[2].legend(loc='upper right', fontsize=8)
        cm = plt.get_cmap('tab10')
        for i, k in enumerate(K.CORE): s = series(comp, 'baseline', 10, date, 's_' + k, tmap); ax[3].plot(s.index, s.values, lw=0.9, color=cm(i), label=NAME[k])
        ax[3].set_ylabel('Normalized metrics S, 10 bars'); ax[3].legend(loc='upper right', ncol=4, fontsize=6)
        for N in (5, 10, 20): s = series(comp, 'baseline', N, date, 'pressure', tmap); ax[4].plot(s.index, s.values, color=COL[N], lw=1.0, label=f'{N} bars')
        ax[4].set_ylim(0, 100); ax[4].set_ylabel('Pressure (0-100)'); ax[4].legend(loc='upper right', ncol=3, fontsize=8)
        s = series(comp, 'baseline', 10, date, 'magnitude_agreement', tmap); ax[5].plot(s.index, s.values, color='tab:brown', lw=1.1, label='MagnitudeAgreement')
        s = series(comp, 'baseline', 10, date, 'sign_consensus', tmap); ax[5].plot(s.index, s.values, color='tab:purple', lw=1.1, label='SignConsensus'); ax[5].set_ylim(0, 100); ax[5].set_ylabel('0-100, 10 bars; not a probability'); ax[5].legend(loc='upper right', fontsize=8)
        for i in (1, 2, 3): ax[i].set_ylim(-100, 100); ax[i].axhline(0, color='grey', lw=0.6)
        bands(ax, ds, date, tmap); ax[5].xaxis.set_major_formatter(mdates.DateFormatter('%H:%M'))
        fig.text(0.01, 0.005, 'Red bands: bars excluded by research eligibility mask v2. Missing windows are gaps, never zeros. Time axis is real market time. The first calibration session is unavailable by construction.', fontsize=8)
        fig.tight_layout(rect=(0, 0.01, 1, 1)); fig.savefig(f'{C.OUT_R}/chart_baseline_{date}.png', dpi=110); plt.close(fig)
        # comparison chart, 10 bars
        fig, ax = plt.subplots(5, 1, figsize=(14, 15), sharex=True)
        ax[0].plot(b.t, b.fut_close, color='k', lw=1); ax[0].set_ylabel('NIFTY futures close'); ax[0].set_title(f'{date} ({bucket}) 10-bar composite: baseline versus labelled research comparisons (no variant is selected against returns)', fontsize=10)
        pairs = [('inverted_md', 'Inverted MicroDev (Phase 1 / Dashboard display sign)'), ('all_global', 'Global calibration everywhere'), ('no_activity', 'Excluding Activity Dir (traded flow carried by Fut Enriched)'), ('tob_md5', 'Options MicroDev5 as dimensionless TOB5 form')]
        for i, (v, lab) in enumerate(pairs, start=1):
            s0 = series(comp, 'baseline', 10, date, 'C', tmap); s1 = series(comp, v, 10, date, 'C', tmap)
            ax[i].plot(s0.index, s0.values, color='#2a6fbb', lw=1.2, label='baseline'); ax[i].plot(s1.index, s1.values, color='#d1495b', lw=1.0, ls='--', label=lab); ax[i].set_ylim(-100, 100); ax[i].axhline(0, color='grey', lw=0.6); ax[i].legend(loc='upper right', fontsize=8); ax[i].set_ylabel('Composite C')
        bands(ax, ds, date, tmap); ax[-1].xaxis.set_major_formatter(mdates.DateFormatter('%H:%M'))
        fig.tight_layout(); fig.savefig(f'{C.OUT_R}/chart_compare_{date}.png', dpi=110); plt.close(fig)
    print('charts written')

if __name__ == '__main__': main()
