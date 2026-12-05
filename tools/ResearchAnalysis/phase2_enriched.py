"""Nine-metric extension, step 1: Options Enriched Dir oracle parity (5/10/20 bars, all 17 sessions), metric-specific support sidecar, coverage and counts.
Reads authorized development exports only; no replay; nothing here looks at prices or outcomes."""
import os, sys, json, hashlib, numpy as np, pandas as pd
sys.path.insert(0, os.path.dirname(__file__))
from nsr import config as C, eligibility as E, composite as K, enriched as EN
from nsr.loader import load_research_dataset

def sha(p):
    h = hashlib.sha256(); h.update(open(p, 'rb').read()); return h.hexdigest()

def main():
    os.makedirs(C.OUT_N, exist_ok=True)
    ds = load_research_dataset(C.DATASET, C.MASK, C.REGISTRY, C.MANIFEST_DEV)
    frames = [EN.day_oracle(C.DATASET, s) for s in ds.sessions]; orc = pd.concat(frames, ignore_index=True)
    orc['specific_support'] = ((orc.n_enr_ce == 5) & (orc.n_enr_pe == 5) & (orc.enr_ratio_defined == 1)).astype(int)
    side = orc[['date', 'bar_seq', 'window_bars', 'n_enr_ce', 'n_enr_pe', 'enr_ratio_defined', 'specific_support']]
    p = C.OUT_N + '/enriched_support_v1.csv'; side.to_csv(p, index=False)
    json.dump({'schema': 'nifty-research-enriched-support/1', 'definition': 'contracts with a stored enriched row in EVERY bar of the window per side (production FlowComplete); ratio defined when both sides have usable Num and Den > 0; specific_support = 5 CE and 5 PE contracts and ratio defined',
               'mask_sha256': ds.provenance['mask']['sha256'], 'dataset_manifest_sha256': ds.provenance['dataset']['manifest_sha256'], 'sessions': ds.sessions, 'file_sha256': sha(p), 'rows': len(side)}, open(C.OUT_N + '/enriched_support_provenance_v1.json', 'w'), indent=1)
    # oracle parity
    cmp = orc[orc.d_raw.notna() | orc.o_raw.notna()].copy()
    both = cmp[cmp.d_raw.notna() & cmp.o_raw.notna()]
    def close(a, b): return np.isclose(a, b, rtol=1e-12, atol=1e-9) | (a.isna() & b.isna())
    res = []
    for N in (5, 10, 20):
        g = orc[orc.window_bars == N]; b = both[both.window_bars == N]
        dataset_vals = g[g.d_raw.notna()]; oracle_only = g[g.d_raw.isna() & g.o_raw.notna()]
        res.append({'window': N, 'dataset_rows_with_value': len(dataset_vals), 'compared': len(b), 'raw_match': int(close(b.d_raw, b.o_raw).sum()), 'num_match': int(close(b.d_num, b.o_num).sum()), 'den_match': int(close(b.d_den, b.o_den).sum()),
                    'ratio_presence_match': int(((b.d_den.notna()) == (b.o_den.notna())).sum()), 'dataset_value_but_no_oracle': int((g.d_raw.notna() & g.o_raw.isna()).sum()), 'oracle_value_but_dataset_empty': len(oracle_only),
                    'oracle_value_dataset_empty_eligible_rows': int(oracle_only.eligible_row.sum()), 'sessions': g.date.nunique()})
    pd.DataFrame(res).to_csv(C.OUT_N + '/enriched_parity_oracle.csv', index=False); print(pd.DataFrame(res).to_string())
    # coverage (strict sample), eight versus nine
    df = ds.df.merge(side, on=['date', 'bar_seq', 'window_bars'], how='left', validate='one_to_one')
    ds.df = df
    cov = []
    for N in (5, 10, 20):
        d = df[df.window_bars == N]
        base8 = ds.aligned(E.PRIMARY, True)[d.index]; en = ds.sample('o_enriched', True)[d.index] & (d.specific_support == 1)
        nine = base8 & en
        ratio = d.opt_enriched_dir_num / d.opt_enriched_dir_den * 100
        cov.append({'window': N, 'windows_total': len(d), 'eight_metric_complete_strict': int(base8.sum()), 'nine_metric_complete_strict': int(nine.sum()), 'lost_by_enriched': int((base8 & ~en).sum()),
                    'enriched_alone_strict_sample': int(en.sum()), 'enriched_mask_support_and_integrity': int(((d.integrity_eligible == 1) & (d.sup_o_enriched == 1)).sum()),
                    'enriched_value_missing_among_integrity_supported': int(((d.integrity_eligible == 1) & (d.sup_o_enriched == 1) & ratio.isna()).sum()),
                    'enriched_den_zero_among_integrity_supported': int(((d.integrity_eligible == 1) & (d.sup_o_enriched == 1) & (d.opt_enriched_dir_den.fillna(0) <= 0)).sum()),
                    'specific_support_false_but_mask_support': int(((d.integrity_eligible == 1) & (d.sup_o_enriched == 1) & (d.specific_support != 1)).sum())})
        per = pd.DataFrame({'date': d.date, 'eight': base8, 'nine': nine}).groupby('date').sum().astype(int).reset_index(); per['window'] = N; per.to_csv(C.OUT_N + f'/coverage_per_session_N{N}.csv', index=False)
    pd.DataFrame(cov).to_csv(C.OUT_N + '/coverage_eight_vs_nine.csv', index=False); print(pd.DataFrame(cov).T.to_string())

if __name__ == '__main__': main()
