"""Summaries of window_masks_v3.csv + the dataset's rolling files (read-only). Usage: python summarize_masks.py <dataset_v3 root> <folder with window_masks_v3.csv>"""
import sys, os, pandas as pd
root, out = sys.argv[1], sys.argv[2]
m = pd.read_csv(out + '/window_masks_v3.csv'); m['dte_bucket'] = m.dte_calendar_days.clip(upper=2).map({0: 'DTE0', 1: 'DTE1', 2: 'DTE2+'})
roll = []
for d in sorted(x for x in os.listdir(root + '/days') if x.startswith('2026')):
    x = pd.read_csv(f'{root}/days/{d}/nifty_{d}_rolling_windows_v3.csv', dtype=str); x['date'] = d; roll.append(x)
r = pd.concat(roll); r['bar_seq'] = r.bar_seq.astype(int); r['window_bars'] = r.window_bars.astype(int)
j = m.merge(r, on=['date', 'bar_seq', 'window_bars'], suffixes=('', '_r'))
raw = [c for c in r.columns if c.endswith('_raw')]
e = j[j.integrity_eligible == 1]
a = e.groupby('window_bars')[raw].agg(lambda s: s.notna().sum()).T; a.index.name = 'metric_non_empty_integrity_eligible'
a.to_csv(out + '/metric_availability_by_window.csv')
s = m.groupby(['date', 'window_bars'])[['structural', 'production_eligible', 'integrity_eligible', 'cc8_nonempty', 'cc8_full_basket', 'cc8_full_basket_no_lump']].sum().reset_index()
s['universe'] = s.date.map(m.groupby('date').universe_contracts.first()); s.to_csv(out + '/layers_by_session_window.csv', index=False)
c = m.groupby(['date', 'dte_bucket', 'window_bars'])[['integrity_eligible', 'cc8_full_basket']].sum().reset_index(); c.to_csv(out + '/complete_case_by_session_dte.csv', index=False)
pm = m.groupby(['date', 'window_bars'])[[c for c in m.columns if c.startswith('any_') or c.startswith('full_')]].sum().reset_index(); pm.to_csv(out + '/metric_coverage_by_session.csv', index=False)
print(a.to_string())
# exclusions assertion
bad = {'2026-12-01': [206, 208, 209], '2026-11-30': [179, 191, 194, 200, 201, 216, 250]}
for d, bs in bad.items():
    x = m[m.date == d]; ok = True; n = 0
    for _, w in x.iterrows():
        lo = w.bar_seq - w.window_bars + 1
        if any(lo <= b <= w.bar_seq for b in bs):
            n += 1; ok &= (w.integrity_eligible == 0 and w.cc8_full_basket == 0)
    print(d, 'windows containing a recorded contaminated bar:', n, 'all excluded from integrity/cc8 sets:', ok)
# rates by universe
for u, g in m.groupby('universe_contracts'):
    n = g[g.window_bars == 5]
    print('universe', u, 'N=5 windows', len(n), 'structural', n.structural.sum(), 'integrity/structural %.1f%%' % (100 * n.integrity_eligible.sum() / n.structural.sum()),
          'cc8_full/integrity %.1f%%' % (100 * n.cc8_full_basket.sum() / n.integrity_eligible.sum()))
