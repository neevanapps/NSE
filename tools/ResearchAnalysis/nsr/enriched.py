"""Options Enriched Dir: independent oracle from per-contract bar rows and metric-specific constituent support (research eligibility extension, separate sidecar; the mask v2 is untouched).
Production definition (NiftySignal.MarketSummary.OptionSummaryCalculator): per contract and window, FlowComplete = a stored row exists for EVERY bar of the window (and the first and last bar exist).
Per side: Raw = Num = sum(EnrichedDelta), Den = sum(EnrichedBuy + EnrichedSell + EnrichedUnknown) over FlowComplete contracts. Direction (CE - PE): Raw = Num = Num_CE - Num_PE, Den = Den_CE + Den_PE, ratio = Num/Den*100,
produced only when both sides have a usable Raw, Num and Den > 0; otherwise Raw only (no ratio). EnrichedDelta = aggressor buy - aggressor sell (quote-derived at the trade tick, tick-rule fallback)."""
import numpy as np, pandas as pd

def _cum(df, col, nbars):
    out = {}
    for tok, g in df.groupby('token'):
        a = np.zeros(nbars + 2); seq = g.bar_seq.to_numpy(); a[seq] = g[col].to_numpy(); out[str(tok)] = np.cumsum(a)
    return out

def day_oracle(root, date):
    D = f'{root}/days/{date}/nifty_{date}_'
    roll = pd.read_csv(D + 'rolling_windows_v3.csv', dtype=str)
    o = pd.read_csv(D + 'option_contract_bars_long.csv', usecols=['bar_seq', 'token', 'os2_enriched_buy', 'os2_enriched_sell', 'os2_enriched_unknown', 'os2_enriched_delta'])
    nb = int(o.bar_seq.max()); o['present'] = o[['os2_enriched_buy', 'os2_enriched_sell', 'os2_enriched_unknown', 'os2_enriched_delta']].notna().all(axis=1).astype(int)
    o['tot'] = o.os2_enriched_buy.fillna(0) + o.os2_enriched_sell.fillna(0) + o.os2_enriched_unknown.fillna(0); o['dlt'] = o.os2_enriched_delta.fillna(0)
    cp, cd, ct = _cum(o, 'present', nb), _cum(o, 'dlt', nb), _cum(o, 'tot', nb)
    rows = []
    for _, r in roll.iterrows():
        n = int(r.window_bars); e = int(r.bar_seq); lo = e - n + 1
        ce = [t for t in str(r.basket_ce_tokens).split('|') if t and t != 'nan']; pe = [t for t in str(r.basket_pe_tokens).split('|') if t and t != 'nan']
        if not ce and not pe or lo < 1: continue
        def side(toks):
            ok = [t for t in toks if t in cp and cp[t][e] - cp[t][lo - 1] == n]
            return len(ok), sum(cd[t][e] - cd[t][lo - 1] for t in ok), sum(ct[t][e] - ct[t][lo - 1] for t in ok)
        nce, dce, tce = side(ce); npe, dpe, tpe = side(pe)
        ratio_ok = nce > 0 and npe > 0 and tce > 0 and tpe > 0
        rows.append({'date': date, 'bar_seq': e, 'window_bars': n, 'n_enr_ce': nce, 'n_enr_pe': npe, 'o_raw': (dce - dpe) if nce > 0 and npe > 0 else np.nan, 'o_num': (dce - dpe) if ratio_ok else np.nan,
                     'o_den': (tce + tpe) if ratio_ok else np.nan, 'enr_ratio_defined': int(ratio_ok),
                     'd_raw': float(r.opt_enriched_dir_raw) if isinstance(r.opt_enriched_dir_raw, str) and r.opt_enriched_dir_raw not in ('', 'nan') else np.nan,
                     'd_num': float(r.opt_enriched_dir_num) if isinstance(r.opt_enriched_dir_num, str) and r.opt_enriched_dir_num not in ('', 'nan') else np.nan,
                     'd_den': float(r.opt_enriched_dir_den) if isinstance(r.opt_enriched_dir_den, str) and r.opt_enriched_dir_den not in ('', 'nan') else np.nan,
                     'eligible_row': int(r.window_eligible == 'true')})
    return pd.DataFrame(rows)

def attach_support(ds, folder):
    """Merge the metric-specific Options Enriched support sidecar into ds.df. Fails closed on any identity mismatch."""
    import json, hashlib, os
    from .loader import DatasetRefusal
    pp, cp = os.path.join(folder, 'enriched_support_provenance_v1.json'), os.path.join(folder, 'enriched_support_v1.csv')
    if not (os.path.isfile(pp) and os.path.isfile(cp)): raise DatasetRefusal('Options Enriched support sidecar is missing')
    prov = json.load(open(pp, encoding='utf-8'))
    if hashlib.sha256(open(cp, 'rb').read()).hexdigest() != prov['file_sha256']: raise DatasetRefusal('Options Enriched support file hash mismatch')
    if prov['mask_sha256'] != ds.provenance['mask']['sha256'] or prov['dataset_manifest_sha256'] != ds.provenance['dataset']['manifest_sha256']: raise DatasetRefusal('Options Enriched support is bound to a different mask or dataset')
    if set(prov['sessions']) != set(ds.sessions): raise DatasetRefusal('Options Enriched support covers different sessions')
    side = pd.read_csv(cp); n = len(ds.df)
    if side.duplicated(['date', 'bar_seq', 'window_bars']).any(): raise DatasetRefusal('Options Enriched support has duplicated keys')
    k = ds.df[['date', 'bar_seq', 'window_bars']].merge(side[['date', 'bar_seq', 'window_bars']], how='right', indicator=True)
    if (k._merge == 'right_only').any(): raise DatasetRefusal('Options Enriched support has rows the rolling windows do not')
    ds.df = ds.df.merge(side, on=['date', 'bar_seq', 'window_bars'], how='left', validate='one_to_one')
    if len(ds.df) != n: raise DatasetRefusal('Options Enriched support changed the row count')
    for c in ('n_enr_ce', 'n_enr_pe', 'enr_ratio_defined', 'specific_support'): ds.df[c] = ds.df[c].fillna(0).astype(int)    # no basket / no window = unsupported
    return prov

def enriched_sample(ds, strict=True):
    """Strict sample for Options Enriched: mask v2 rules + production-specific constituent support + defined ratio."""
    return ds.sample('o_enriched', strict, 'raw') & (ds.df.specific_support == 1)
