"""Builds the separately versioned research eligibility mask (v2) next to, never inside, dataset v3.
python -m nsr.build_mask --dataset <dataset_v3> --out <mask folder> --registry <session_registry.json> --manifest-dev <manifest_dev.json>
Reads: rolling_windows_v3, bars_wide, futures_depth5_bars, options_depth5_bars_long, option_contract_bars_long (dataset v3) and the frozen raw ticks (futures receipts only).
"""
import argparse, csv, hashlib, json, os, sys, datetime
import numpy as np, pandas as pd
from . import eligibility as E
from .rawscan import scan_futures

def sha256(path):
    h = hashlib.sha256()
    with open(path, 'rb') as f:
        for b in iter(lambda: f.read(1 << 20), b''): h.update(b)
    return h.hexdigest()

def authorized_dates(registry_path, manifest_dev_path):
    man = json.load(open(manifest_dev_path, encoding='utf-8')); reg = json.load(open(registry_path, encoding='utf-8'))
    dev = set()
    parts = man.get('partitions', {})
    d = parts.get('development') if isinstance(parts, dict) else None
    if isinstance(d, dict): d = d.get('dates', d.get('sessions'))
    for x in d or []: dev.add(x if isinstance(x, str) else x.get('date'))
    for s in reg.get('sessions', []):
        if s.get('authorization') == 'authorized' and s.get('partition') == 'development': dev.add(s['date'])
    return dev

def _sod(s): return int(s[11:13]) * 3600 + int(s[14:16]) * 60 + float(s[17:].rstrip('Z').split('+')[0])

def _flag(df, bar_col, tok_col, ok, nbars):
    """-> {token: cumulative count of unsupported bars} where ok is a boolean Series aligned to df; absent rows count as unsupported."""
    out = {}
    for tok, g in df.assign(_ok=ok).groupby(tok_col):
        a = np.zeros(nbars + 1, dtype=np.int32)
        bad = np.ones(nbars + 1, dtype=np.int32); bad[0] = 0
        seq = g[bar_col].astype(int).to_numpy(); bad[seq] = (~g['_ok'].to_numpy()).astype(np.int32)
        out[str(tok)] = np.cumsum(bad)
    return out

def build_day(root, date, scan, extra):
    D = f'{root}/days/{date}/nifty_{date}_'
    roll = pd.read_csv(D + 'rolling_windows_v3.csv', dtype=str)
    bars = pd.read_csv(D + 'bars_wide.csv', dtype=str, usecols=['bar_seq', 'start_utc', 'end_utc', 'flag_zero_duration', 'event_bars_closed'])
    nb = len(bars); bseq = bars.bar_seq.astype(int)
    zd = dict(zip(bseq, bars.flag_zero_duration == 'true'))
    lump = dict(zip(bseq, ~bars.event_bars_closed.isin(['', '1'])))
    reasons = E.classify_bars(list(zip(bseq, bars.start_utc.map(_sod), bars.end_utc.map(_sod))), scan['gaps'], extra.get('recorded'))
    fut = pd.read_csv(D + 'futures_depth5_bars.csv', dtype=str, usecols=['bar_seq', 'depth_valid_events', 'microdev5_valid_events', 'ofi5_net'])
    fs = fut.bar_seq.astype(int)
    def fcum(ok):
        bad = np.ones(nb + 1, dtype=np.int32); bad[0] = 0
        for s, o in zip(fs, ok): bad[s] = 0 if (o or zd.get(s)) else 1
        return np.cumsum(bad)
    f_depth = fcum(fut.depth_valid_events.astype(float) > 0); f_md5 = fcum(fut.microdev5_valid_events.astype(float) > 0); f_ofi5 = fcum(fut.ofi5_net.notna() & (fut.ofi5_net != ''))
    od = pd.read_csv(D + 'options_depth5_bars_long.csv', dtype=str, usecols=['bar_seq', 'token', 'depth_valid_events', 'microdev5_valid_events', 'ofi5_net'])
    od['b'] = od.bar_seq.astype(int)
    zdv = od.b.map(zd).fillna(False).to_numpy()
    c_depth = _flag(od, 'b', 'token', (od.depth_valid_events.astype(float) > 0).to_numpy() | zdv, nb)
    c_md5 = _flag(od, 'b', 'token', (od.microdev5_valid_events.astype(float) > 0).to_numpy() | zdv, nb)
    ofi_any = {}
    for tok, g in od[od.ofi5_net.notna()].groupby('token'):
        a = np.zeros(nb + 1, dtype=np.int32); a[g.b.to_numpy()] = 1; ofi_any[str(tok)] = np.cumsum(a)
    oc = pd.read_csv(D + 'option_contract_bars_long.csv', dtype=str, usecols=['bar_seq', 'token', 'os2_activity_per_s', 'os3_delta_start', 'os3_delta_end'])
    oc['b'] = oc.bar_seq.astype(int)
    zdc = oc.b.map(zd).fillna(False).to_numpy()
    c_act = _flag(oc, 'b', 'token', oc.os2_activity_per_s.notna().to_numpy() | zdc, nb)
    dstart = {(int(b), str(t)): v for b, t, v in zip(oc.b, oc.token, oc.os3_delta_start) if isinstance(v, str) and v != ''}
    dend = {(int(b), str(t)): v for b, t, v in zip(oc.b, oc.token, oc.os3_delta_end) if isinstance(v, str) and v != ''}
    rows = []
    for _, r in roll.iterrows():
        n = int(r.window_bars); e = int(r.bar_seq); lo = e - n + 1
        seqs = [s for s in range(lo, e + 1) if s >= 1]
        complete = r.window_complete == 'true' and len(seqs) == n
        causal, retro, names = E.window_contamination(reasons, seqs)
        ce = [t for t in str(r.basket_ce_tokens).split('|') if t and t != 'nan']; pe = [t for t in str(r.basket_pe_tokens).split('|') if t and t != 'nan']
        exp_side = 5
        def side(cum_by_tok, toks):
            return sum(1 for t in toks if t in cum_by_tok and E.all_bars_ok(cum_by_tok[t], lo, e)) if complete else 0
        n_depth_ce, n_depth_pe = side(c_depth, ce), side(c_depth, pe)
        n_md_ce, n_md_pe = side(c_md5, ce), side(c_md5, pe)
        n_act_ce, n_act_pe = side(c_act, ce), side(c_act, pe)
        n_ofi_ce = sum(1 for t in ce if t in ofi_any and ofi_any[t][e] - ofi_any[t][lo - 1] > 0) if complete else 0
        n_ofi_pe = sum(1 for t in pe if t in ofi_any and ofi_any[t][e] - ofi_any[t][lo - 1] > 0) if complete else 0
        n_gk_ce = sum(1 for t in ce if (lo, t) in dstart and (e, t) in dend) if complete else 0
        n_gk_pe = sum(1 for t in pe if (lo, t) in dstart and (e, t) in dend) if complete else 0
        val = lambda c: isinstance(r[c], str) and r[c] != '' and r[c] != 'nan'
        fut_full = complete and E.all_bars_ok(f_depth, lo, e)
        sup = {
            'f_price': val('fut_price_dir_raw'), 'f_strict': val('fut_strict_dir_raw'), 'f_enriched': val('fut_enriched_dir_raw'), 'f_ofi_l1': val('fut_ofi_l1_raw'), 'f_md_l1': val('fut_microdev_l1_raw'),
            'f_ofi5': val('fut_ofi5_raw') and complete and E.all_bars_ok(f_ofi5, lo, e), 'f_md5': val('fut_microdev5_raw') and complete and E.all_bars_ok(f_md5, lo, e), 'f_depth': val('fut_depth_l5_raw') and fut_full,
            'o_strict': val('opt_strict_dir_raw') and n_act_ce == exp_side and n_act_pe == exp_side, 'o_enriched': val('opt_enriched_dir_raw') and n_act_ce == exp_side and n_act_pe == exp_side,
            'o_activity': val('opt_activity_dir_raw') and n_act_ce == exp_side and n_act_pe == exp_side, 'o_ofi_l1': val('opt_ofi_l1_dir_raw') and n_act_ce == exp_side and n_act_pe == exp_side,
            'o_md_l1': val('opt_microdev_l1_dir_raw') and n_act_ce == exp_side and n_act_pe == exp_side,
            'o_greek': val('opt_greek_delta_dir_raw') and n_gk_ce == exp_side and n_gk_pe == exp_side,
            'o_ofi5': val('opt_ofi5_dir_raw') and n_ofi_ce == exp_side and n_ofi_pe == exp_side, 'o_md5': val('opt_microdev5_dir_raw') and n_md_ce == exp_side and n_md_pe == exp_side,
            'o_depth': val('opt_depth_l5_dir_raw') and n_depth_ce == exp_side and n_depth_pe == exp_side,
        }
        pf = lambda c: int(float(r[c])) if isinstance(r[c], str) and r[c] not in ('', 'nan') else -1
        xcheck = (pf('opt_ce_contracts') in (-1, n_depth_ce) and pf('opt_pe_contracts') in (-1, n_depth_pe)) and pf('opt_depth_microdev5_contracts') in (-1, n_md_ce + n_md_pe) \
                 and pf('opt_depth_ofi5_contracts') in (-1, n_ofi_ce + n_ofi_pe) and pf('opt_greek_delta_valid') in (-1, n_gk_ce + n_gk_pe)
        prod = r.window_eligible == 'true'
        integrity = prod and causal == 0 and retro == 0
        lump_n = sum(1 for s in seqs if lump.get(s))
        row = {'date': date, 'bar_seq': e, 'window_bars': n, 'dte_calendar_days': int(float(r.dte_calendar_days)) if isinstance(r.dte_calendar_days, str) and r.dte_calendar_days != '' else -1,
               'structural': int(complete and r.window_pre_signal_bars == '0'), 'production_eligible': int(prod),
               'gap_causal_bars': causal, 'recorded_only_bars': retro, 'contamination': ';'.join(names), 'integrity_eligible': int(integrity),
               'lump_bars': lump_n, 'lump_free': int(lump_n == 0), 'zero_duration_bars': int(float(r.window_zero_duration_bars)) if isinstance(r.window_zero_duration_bars, str) and r.window_zero_duration_bars != '' else 0,
               'n_depth_ce': n_depth_ce, 'n_depth_pe': n_depth_pe, 'n_micro_ce': n_md_ce, 'n_micro_pe': n_md_pe, 'n_ofi_ce': n_ofi_ce, 'n_ofi_pe': n_ofi_pe,
               'n_greek_ce': n_gk_ce, 'n_greek_pe': n_gk_pe, 'n_activity_ce': n_act_ce, 'n_activity_pe': n_act_pe, 'production_counts_agree': int(xcheck)}
        for k, v in sup.items(): row['sup_' + k] = int(bool(v))
        p8 = all(sup[m] for m in E.PRIMARY)
        row['primary8_supported'] = int(p8)
        row['cc8_strict'] = int(integrity and row['lump_free'] and p8)
        row['cc8_broad'] = int(integrity and p8)
        rows.append(row)
    return rows

def main(argv=None):
    ap = argparse.ArgumentParser(); ap.add_argument('--dataset', required=True); ap.add_argument('--out', required=True)
    ap.add_argument('--registry', required=True); ap.add_argument('--manifest-dev', required=True); ap.add_argument('--dates', nargs='*')
    a = ap.parse_args(argv)
    man_path = a.dataset + '/manifest.json'; man = json.load(open(man_path, encoding='utf-8'))
    auth = authorized_dates(a.registry, a.manifest_dev)
    dates = a.dates or [d['date'] for d in man['days']]
    bad = [d for d in dates if d not in auth]
    if bad: sys.exit(f'REFUSED: unauthorized sessions {bad}')
    os.makedirs(a.out, exist_ok=True)
    allrows, prov_days, evidence = [], {}, {}
    for d in dates:
        info = next(x for x in man['days'] if x['date'] == d)
        raw = f'{a.dataset}/raw/{d}'
        rawman = json.load(open(raw + '/manifest.json', encoding='utf-8'))
        scan = scan_futures(raw + '/ticks.jsonl.gz', info['futureToken'], E.LO_UTC_S, E.CLOSE_UTC_S)
        rec = E.RECORDED.get(d)
        rows = build_day(a.dataset, d, scan, {'recorded': rec})
        for r in rows: r['universe_contracts'] = info['universeContracts']
        allrows += rows
        evidence[d] = {'gaps_gt5s': [{'start_s': g[0], 'end_s': g[1], 'gap_s': round(g[1] - g[0], 3)} for g in scan['gaps']], 'late_ge10s': scan['late_ge10s'], 'late_max_s': scan['late_max_s'], 'recorded': rec}
        files = {n: sha256(f'{a.dataset}/days/{d}/nifty_{d}_{n}.csv') for n in ('rolling_windows_v3', 'bars_wide', 'futures_depth5_bars', 'options_depth5_bars_long', 'option_contract_bars_long')}
        prov_days[d] = {'files_sha256': files, 'raw_ticks_sha256_gz': rawman['sha256Gz'], 'rolling_rows': int(sum(1 for r in rows))}
        print(d, 'windows', len(rows), 'gaps', len(scan['gaps']), flush=True)
    df = pd.DataFrame(allrows)
    cols = list(df.columns); df = df[cols]
    mask_path = a.out + '/eligibility_mask_v2.csv'; df.to_csv(mask_path, index=False)
    prov = {'schema': E.MASK_SCHEMA, 'rule_version': E.RULE_VERSION, 'gap_threshold_s': E.GAP_S, 'catchup_s': E.CATCHUP_S,
            'created_utc': datetime.datetime.now(datetime.timezone.utc).isoformat(timespec='seconds'),
            'dataset': {'root': a.dataset, 'manifest_sha256': sha256(man_path), 'git_commit': man['code']['gitCommit'], 'exported_at_utc': man['exportedAtUtc'], 'schema_version': man['schemaVersion'], 'dates': dates},
            'authorization': {'registry_sha256': sha256(a.registry), 'manifest_dev_sha256': sha256(a.manifest_dev)},
            'mask': {'file': 'eligibility_mask_v2.csv', 'sha256': sha256(mask_path), 'rows': len(df), 'key': ['date', 'bar_seq', 'window_bars']},
            'metrics': {k: v[0] for k, v in E.METRICS.items()}, 'primary': list(E.PRIMARY), 'days': prov_days,
            'note': 'research eligibility only; not the production Execution integrity policy; no production FeedGap events injected; Level-5 sidecar values untouched'}
    json.dump(prov, open(a.out + '/eligibility_provenance_v2.json', 'w'), indent=1)
    json.dump(evidence, open(a.out + '/gap_evidence_v2.json', 'w'), indent=1)
    print('mask rows', len(df), 'sha256', prov['mask']['sha256'])

if __name__ == '__main__': main()
