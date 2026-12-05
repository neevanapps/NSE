"""Refinement item 2: why is Options Activity Dir negative on average? Decomposition from the existing dataset only (no replay).
Activity Dir (production OptionSummary): num = A_CE - A_PE, den = A_CE + A_PE, A_side = SUM over basket contracts of ActQty/ActDur (contracts per second, a traded-QUANTITY rate, no aggressor side).
Hence A_CE = (den+num)/2 and A_PE = (den-num)/2 exactly. Contract-level decomposition uses the bars of the strict-sample N=5 windows and the band basket of each bar."""
import os, sys, numpy as np, pandas as pd
sys.path.insert(0, os.path.dirname(__file__))
from nsr import config as C, eligibility as E
from nsr.loader import load_research_dataset
from nsr.stats import describe, session_weights

def main():
    os.makedirs(C.OUT_R, exist_ok=True)
    ds = load_research_dataset(C.DATASET, C.MASK, C.REGISTRY, C.MANIFEST_DEV); df = ds.df
    rows, mir, off_rows, prem_rows = [], [], [], []
    for N in (5, 10, 20):
        m = (df.window_bars == N) & ds.sample('o_activity', True); d = df[m]
        col = E.METRICS['o_activity'][0]; a = (d[col + '_den'] + d[col + '_num']) / 2; b = (d[col + '_den'] - d[col + '_num']) / 2
        t = d[['date', 'bar_seq', 'dte_bucket']].assign(ce=a.values, pe=b.values, x=(d[col + '_num'] / d[col + '_den'] * 100).values)
        for key, g in [('ALL', t)] + [(k, g) for k, g in t.groupby('dte_bucket')] + [(k, g) for k, g in t.groupby('date')]:
            w = session_weights(g.date.to_numpy())
            rows.append({'window': N, 'group': key, 'obs': len(g), 'sessions': g.date.nunique(), 'median_ratio_pct': g.x.median(), 'share_negative': float((g.x < 0).mean()), 'median_ce_rate': g.ce.median(), 'median_pe_rate': g.pe.median(),
                         'median_pe_over_ce_rate': float((g.pe / g.ce).median()), 'weighted_mean_ratio_pct': float((g.x * w).sum() / w.sum())})
    pd.DataFrame(rows).to_csv(C.OUT_R + '/activity_offset_by_group.csv', index=False)
    # contract level (bars of the strict N=5 windows)
    acc = []
    for s in ds.sessions:
        w5 = df[(df.date == s) & (df.window_bars == 5) & ds.sample('o_activity', True)]
        need = set()
        for e in w5.bar_seq: need.update(range(e - 4, e + 1))
        if not need: continue
        o = pd.read_csv(f'{C.DATASET}/days/{s}/nifty_{s}_option_contract_bars_long.csv', usecols=['bar_seq', 'side', 'strike', 'roles', 'band_basket_id', 'os2_total_quantity', 'last_price_end', 'bid_end', 'ask_end', 'dte_days'])
        bw = pd.read_csv(f'{C.DATASET}/days/{s}/nifty_{s}_bars_wide.csv', usecols=['bar_seq', 'duration_s'])
        o = o[o.bar_seq.isin(need) & o.roles.fillna('').str.split('|').apply(lambda r: 'band' in r)]
        o['centre'] = o.band_basket_id.str.extract(r'BAND-(\d+)-')[0].astype(float); o['offset'] = ((o.strike - o.centre) / 50).round().astype(int)
        o = o.merge(bw, on='bar_seq'); o['mid'] = (o.bid_end + o.ask_end) / 2; o['session'] = s; o['dte_bucket'] = ds.df[ds.df.date == s].dte_bucket.iloc[0]
        acc.append(o[['session', 'dte_bucket', 'bar_seq', 'side', 'offset', 'os2_total_quantity', 'duration_s', 'last_price_end', 'mid', 'strike', 'centre']])
    o = pd.concat(acc); o.to_csv(C.OUT_R + '/_activity_contract_bars.csv.gz', index=False, compression='gzip')
    def rate(g): return g.os2_total_quantity.sum() / g.duration_s.sum()
    # per side and offset (pooled by session weight): mean over sessions of the session rate
    sess_rate = o.groupby(['session', 'side', 'offset']).apply(rate).rename('rate').reset_index()
    prem = o.groupby(['session', 'side', 'offset']).mid.median().rename('mid').reset_index()
    sess_rate = sess_rate.merge(prem, on=['session', 'side', 'offset'])
    tab = sess_rate.groupby(['side', 'offset']).agg(rate_mean_over_sessions=('rate', 'mean'), rate_median_over_sessions=('rate', 'median'), median_mid_premium=('mid', 'median'), sessions=('session', 'nunique')).reset_index()
    tab.to_csv(C.OUT_R + '/activity_by_side_offset.csv', index=False)
    # mirror comparison: CE at +k versus PE at -k are the same moneyness (both OTM for k>0, both ITM for k<0)
    pv = sess_rate.pivot_table(index=['session', 'offset'], columns='side', values='rate').reset_index()
    out = []
    for k in (-2, -1, 0, 1, 2):
        ce = pv[pv.offset == k].set_index('session').CE; pe = pv[pv.offset == -k].set_index('session').PE; j = pd.concat([ce, pe], axis=1).dropna()
        out.append({'ce_offset': k, 'pe_offset': -k, 'moneyness': 'OTM' if k > 0 else ('ITM' if k < 0 else 'ATM'), 'sessions': len(j), 'median_ce_rate': j.CE.median(), 'median_pe_rate': j.PE.median(),
                    'median_pe_over_ce': float((j.PE / j.CE).median()), 'sessions_pe_gt_ce': int((j.PE > j.CE).sum())})
    pd.DataFrame(out).to_csv(C.OUT_R + '/activity_mirror_moneyness.csv', index=False)
    # same-strike comparison and total rates by side per session
    ses = o.groupby(['session', 'dte_bucket', 'side']).apply(lambda g: g.groupby('bar_seq').os2_total_quantity.sum().sum() / g.groupby('bar_seq').duration_s.first().sum()).rename('rate').reset_index().pivot_table(index=['session', 'dte_bucket'], columns='side', values='rate').reset_index()
    ses['pe_over_ce'] = ses.PE / ses.CE; ses.to_csv(C.OUT_R + '/activity_session_rates.csv', index=False)
    # premium: quantity versus premium rank (cheaper contracts trade more contracts); CE vs PE premium level within the basket
    pm = o.groupby(['side']).mid.median(); print('median basket mid premium', pm.to_dict())
    # leave-one-session-out: share of the overall median ratio carried by the largest sessions
    allr = pd.DataFrame(rows); al = allr[(allr.window == 5) & ~allr.group.isin(['ALL', 'DTE0', 'DTE1', 'DTE2+'])]
    print(al[['group', 'obs', 'median_ratio_pct', 'share_negative', 'median_pe_over_ce_rate']].to_string())
    print(allr[(allr.group.isin(['ALL', 'DTE0', 'DTE1', 'DTE2+']))].to_string())
    print(tab.to_string()); print(pd.DataFrame(out).to_string()); print(ses.to_string())


def premium_matched():
    """Per-contract-bar traded-quantity rate (contracts/s), CE versus PE within premium bins (premium = bar-end mid). If premium explained the offset, PE/CE inside a bin would move to 1."""
    o = pd.read_csv(C.OUT_R + '/_activity_contract_bars.csv.gz'); o = o[(o.mid > 0) & (o.duration_s > 0)].copy(); o['r'] = o.os2_total_quantity / o.duration_s
    o['bin'] = pd.cut(o.mid, [0, 50, 100, 150, 1e9], labels=['<50', '50-100', '100-150', '>150'])
    ce_pe = o.groupby(['session', 'bin', 'side'], observed=True).r.mean().unstack('side').dropna().reset_index()
    ce_pe['pe_over_ce'] = ce_pe.PE / ce_pe.CE
    t = ce_pe.groupby('bin', observed=True).agg(session_cells=('session', 'count'), median_pe_over_ce=('pe_over_ce', 'median'), share_pe_gt_ce=('pe_over_ce', lambda v: float((v > 1).mean()))).reset_index()
    allc = o.groupby(['session', 'side']).r.mean().unstack('side').dropna(); t.loc[len(t)] = ['ALL (unmatched)', len(allc), float((allc.PE / allc.CE).median()), float((allc.PE > allc.CE).mean())]
    t.to_csv(C.OUT_R + '/activity_premium_matched.csv', index=False); print(t.to_string())
    # premium level by side, and rate-premium rank correlation
    sp = o.groupby(['session', 'side']).mid.median().unstack('side'); print('median basket premium CE/PE by session (median of sessions):', float(sp.CE.median()), float(sp.PE.median()), 'sessions CE>PE premium', int((sp.CE > sp.PE).sum()), 'of', len(sp))
    from scipy.stats import spearmanr
    print('spearman premium vs rate (contract-bars):', spearmanr(o.mid, o.r)[0])

if __name__ == '__main__': main(); premium_matched()
