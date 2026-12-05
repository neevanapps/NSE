"""Applies DOCUMENTED research eligibility masks to the EXISTING dataset v3 files (read-only on the dataset).
Nothing is rebuilt, no formula changes, no thresholds invented: the only rules used are the ones already fixed before outcome analysis in
docs/research/l5-audit-2026-12-01/forward-prep/04-datasets-and-eligibility.md (rules 1-4) plus 'every expected basket contract present'.
Inputs : <root>/days/<date>/*_rolling_windows_v3.csv, *_bars_wide.csv ; <scan folder>/scan_<date>.json (scan_raw_ticks.py)
Outputs: <out>/window_masks_v3.csv (one row per session, end bar, window size) and <out>/mask_summary.json
Usage  : python apply_eligibility_masks.py <dataset_v3 root> <scan+out folder>
"""
import sys, csv, json, os, collections
root, out = sys.argv[1], sys.argv[2]
man = json.load(open(os.path.join(root, 'manifest.json'), encoding='utf-8'))
DAYS = {d['date']: d for d in man['days']}
# recorded disconnection / gap evidence (forward-prep/01-integrity-report.md); bars are never renumbered
RECORDED = {'2026-11-30': {'short_gap': [179, 191, 194, 200, 216, 250], 'catchup': [201], 'outage': []},
            '2026-12-01': {'short_gap': [197, 203, 222, 236, 240, 242], 'catchup': [223], 'outage': [206, 208, 209]}}
def sod(s): return int(s[11:13]) * 3600 + int(s[14:16]) * 60 + float(s[17:].rstrip('Z').split('+')[0])
EIGHT = {  # primary candidates as assumed for this report (see report): (column, kind, contract-count column that must equal the expected basket size)
    'fut_price_dir': ('fut_price_dir_raw', 'fut', None), 'fut_ofi5': ('fut_ofi5_raw', 'fut', None),
    'fut_microdev5': ('fut_microdev5_raw', 'fut', None), 'fut_depth_l5': ('fut_depth_l5_raw', 'fut', None),
    'opt_greek_delta': ('opt_greek_delta_dir_raw', 'opt', 'greek'), 'opt_ofi5': ('opt_ofi5_dir_raw', 'opt', 'ofi5'),
    'opt_microdev5': ('opt_microdev5_dir_raw', 'opt', 'md5'), 'opt_depth_l5': ('opt_depth_l5_dir_raw', 'opt', 'ofi5')}
def num(s):
    try: return float(s)
    except: return None
rows_out = []
for d, info in DAYS.items():
    scan = json.load(open(f'{out}/scan_{d}.json'))
    bars = list(csv.DictReader(open(f'{root}/days/{d}/nifty_{d}_bars_wide.csv', encoding='utf-8')))
    B = {int(b['bar_seq']): b for b in bars}
    gaps = [(g['start_s'], g['end_s']) for g in scan['futures_gaps_gt5s']]
    bad = {}  # bar -> reason
    for s, b in B.items():
        bs, be = sod(b['start_utc']), sod(b['end_utc'])
        for gs, ge in gaps:
            if bs <= ge and be >= gs: bad[s] = 'receipt gap >5 s (futures) overlaps bar'; break
            if ge <= bs <= ge + 1.0: bad[s] = 'starts within 1 s after a receipt gap (catch-up)'; break
        if be > 10 * 3600 + 0.0 and s not in bad: bad[s] = 'closes after 15:30 IST'
    computed_gap_bars = {s for s, r in bad.items() if 'gap' in r}
    rec = RECORDED.get(d)
    if rec:
        for k, lst in rec.items():
            for s in lst:
                if s not in bad or 'after 15:30' in bad[s]: bad[s] = f'recorded {k}'
    lump = {s: (b['event_bars_closed'] not in ('', '1')) for s, b in B.items()}  # bar closed by a source event that closed several bars (volume lump)
    nominal = {s: sod(b['end_utc']) for s, b in B.items()}
    true_av = {s: max(nominal[s], scan['bar_max_available_s'][s - 1]) for s in B}
    rolling = list(csv.DictReader(open(f'{root}/days/{d}/nifty_{d}_rolling_windows_v3.csv', encoding='utf-8')))
    zd_seq = [s for s, b in B.items() if b['flag_zero_duration'] == 'true']
    for r in rolling:
        n = int(r['window_bars']); e = int(r['bar_seq']); seqs = [s for s in range(e - n + 1, e + 1) if s in B]
        structural = r['window_complete'] == 'true' and r['window_pre_signal_bars'] == '0'
        prod = r['window_eligible'] == 'true'
        reasons = {bad[s] for s in seqs if s in bad}
        integ = prod and not reasons
        # only-zero-duration loss: structural but zero-duration bars are the sole production reason
        exp_n = int(num(r['opt_coverage_expected']) or 0)
        ce, pe = num(r['opt_ce_contracts']), num(r['opt_pe_contracts'])
        full_basket = exp_n > 0 and ce == exp_n / 2 and pe == exp_n / 2 and r['opt_coverage_included'] == r['opt_coverage_expected']
        cnt = {'greek': num(r['opt_greek_delta_valid']), 'ofi5': num(r['opt_depth_ofi5_contracts']), 'md5': num(r['opt_depth_microdev5_contracts'])}
        any_ok, full_ok = {}, {}
        for m, (col, kind, cc) in EIGHT.items():
            v = r[col]
            any_ok[m] = v != ''
            if kind == 'fut': full_ok[m] = v != ''
            else: full_ok[m] = v != '' and full_basket and cnt[cc] == exp_n and (m != 'opt_greek_delta' or num(r['opt_greek_delta_expected']) == exp_n)
        lump_n = sum(1 for s in seqs if lump.get(s))
        av_delay = max(true_av[s] for s in seqs) - nominal[e]
        rows_out.append({'date': d, 'bar_seq': e, 'window_bars': n, 'dte_calendar_days': r['dte_calendar_days'],
                         'universe_contracts': info['universeContracts'], 'structural': int(structural), 'production_eligible': int(prod),
                         'integrity_eligible': int(integ), 'integrity_reasons': ';'.join(sorted(reasons)),
                         'full_basket': int(full_basket), 'ce_contracts': r['opt_ce_contracts'], 'pe_contracts': r['opt_pe_contracts'],
                         'greek_valid': r['opt_greek_delta_valid'], 'greek_expected': r['opt_greek_delta_expected'],
                         'lump_bars_in_window': lump_n, 'cc8_nonempty': int(integ and all(any_ok.values())), 'cc8_full_basket_no_lump': int(integ and lump_n == 0 and all(full_ok.values())), 'cc8_full_basket': int(integ and all(full_ok.values())),
                         **{f'any_{m}': int(integ and any_ok[m]) for m in EIGHT}, **{f'full_{m}': int(integ and full_ok[m]) for m in EIGHT},
                         'zero_duration_bars_in_window': r['window_zero_duration_bars'], 'feed_gap_bars_in_window': r['window_feed_gap_bars'],
                         'available_ist_nominal': r['available_ist'], 'availability_delay_s': round(av_delay, 3)})
    json.dump({'computed_gap_bars': sorted(computed_gap_bars), 'bad': {str(k): v for k, v in bad.items()}}, open(f'{out}/bad_bars_{d}.json', 'w'))
with open(f'{out}/window_masks_v3.csv', 'w', newline='', encoding='utf-8') as f:
    w = csv.DictWriter(f, fieldnames=list(rows_out[0].keys())); w.writeheader(); w.writerows(rows_out)
print('rows', len(rows_out))
