"""Phase 1 step 6: metric redundancy on ALIGNED (pairwise complete, same windows) primary-sample observations. Descriptive only; no selection against returns."""
import os, sys, itertools, numpy as np, pandas as pd
sys.path.insert(0, os.path.dirname(__file__))
import matplotlib; matplotlib.use('Agg')
import matplotlib.pyplot as plt
from scipy.stats import spearmanr, pearsonr
from nsr import config as C, eligibility as E
from nsr.loader import load_research_dataset

NAMED = {'L1_vs_L5': [('f_ofi_l1', 'f_ofi5'), ('f_md_l1', 'f_md5'), ('o_ofi_l1', 'o_ofi5'), ('o_md_l1', 'o_md5')],
         'OFI5_MD5_Depth_futures': [('f_ofi5', 'f_md5'), ('f_ofi5', 'f_depth'), ('f_md5', 'f_depth')],
         'OFI5_MD5_Depth_options': [('o_ofi5', 'o_md5'), ('o_ofi5', 'o_depth'), ('o_md5', 'o_depth')],
         'price_confirmation': [('f_price', 'o_greek')], 'traded_flow': [('f_enriched', 'o_activity'), ('f_strict', 'o_strict'), ('f_enriched', 'o_enriched')]}

def stat(a, b):
    n = len(a)
    if n < 5 or np.std(a) == 0 or np.std(b) == 0: return n, np.nan, np.nan, np.nan
    nz = (a != 0) & (b != 0)
    return n, pearsonr(a, b)[0], spearmanr(a, b)[0], float((np.sign(a[nz]) == np.sign(b[nz])).mean()) if nz.any() else np.nan

def main():
    ds = load_research_dataset(C.DATASET, C.MASK, C.REGISTRY, C.MANIFEST_DEV); df = ds.df
    X = pd.DataFrame({m: ds.score_input(m) for m in E.METRICS}); S = pd.DataFrame({m: ds.sample(m, True) for m in E.METRICS})
    ids = list(E.METRICS); rng = np.random.default_rng(20261205)
    named = {p for v in NAMED.values() for p in v}; prim = set(itertools.combinations(E.PRIMARY, 2)) | {tuple(reversed(p)) for p in itertools.combinations(E.PRIMARY, 2)}
    rows, per_ses, per_dte, boot = [], [], [], []
    for N in C.WINDOWS:
        w = df.window_bars == N
        mats = {k: pd.DataFrame(np.nan, index=ids, columns=ids) for k in ('pearson', 'spearman', 'sign', 'n')}
        for a, b in itertools.combinations(ids, 2):
            m = w & S[a] & S[b]; xa, xb = X[a][m].to_numpy(), X[b][m].to_numpy()
            n, pr, sp, sg = stat(xa, xb)
            rows.append({'window': N, 'a': a, 'b': b, 'n': n, 'sessions': df.date[m].nunique(), 'pearson': pr, 'spearman': sp, 'sign_agreement': sg})
            for k, v in (('pearson', pr), ('spearman', sp), ('sign', sg), ('n', n)): mats[k].loc[a, b] = mats[k].loc[b, a] = v
            d = df[m].assign(xa=xa, xb=xb)
            rs = []
            for s, g in d.groupby('date'):
                if len(g) >= 30:
                    _, _, spr, _ = stat(g.xa.to_numpy(), g.xb.to_numpy())
                    if np.isfinite(spr): rs.append(spr)
            if rs: per_ses.append({'window': N, 'a': a, 'b': b, 'sessions_with_n_ge_30': len(rs), 'median': np.median(rs), 'q25': np.percentile(rs, 25), 'q75': np.percentile(rs, 75), 'min': min(rs), 'max': max(rs)})
            for bk, g in d.groupby('dte_bucket'):
                n2, pr2, sp2, sg2 = stat(g.xa.to_numpy(), g.xb.to_numpy()); per_dte.append({'window': N, 'a': a, 'b': b, 'dte_bucket': bk, 'n': n2, 'sessions': g.date.nunique(), 'spearman': sp2, 'sign_agreement': sg2})
            if N in C.CHART_WINDOWS and ((a, b) in named or (b, a) in named or (a, b) in prim) and len(d) > 50:
                sess = d.date.unique(); groups = {s: g[['xa', 'xb']].to_numpy() for s, g in d.groupby('date')}; vals = []
                for _ in range(300):
                    pick = rng.choice(sess, len(sess), replace=True); arr = np.vstack([groups[s] for s in pick])
                    if np.std(arr[:, 0]) > 0 and np.std(arr[:, 1]) > 0: vals.append(spearmanr(arr[:, 0], arr[:, 1])[0])
                boot.append({'window': N, 'a': a, 'b': b, 'spearman': sp, 'session_bootstrap_q05': np.percentile(vals, 5), 'session_bootstrap_q95': np.percentile(vals, 95), 'reps': len(vals)})
        for k, mt in mats.items(): mt.to_csv(f'{C.OUT}/corr_matrix_{k}_N{N}.csv')
        if N in C.CHART_WINDOWS:
            fig, ax = plt.subplots(figsize=(11, 9.5)); im = ax.imshow(mats['spearman'].fillna(0).to_numpy() + np.eye(len(ids)), vmin=-1, vmax=1, cmap='RdBu_r')
            lab = [C.NAMES[i] for i in ids]; ax.set_xticks(range(len(ids))); ax.set_yticks(range(len(ids))); ax.set_xticklabels(lab, rotation=75, ha='right', fontsize=8); ax.set_yticklabels(lab, fontsize=8)
            for i in range(len(ids)):
                for j in range(len(ids)):
                    v = mats['spearman'].iloc[i, j] if i != j else 1.0
                    ax.text(j, i, '' if np.isnan(v) else f'{v:.2f}', ha='center', va='center', fontsize=6)
            fig.colorbar(im, ax=ax, fraction=0.04); ax.set_title(f'Spearman correlation, aligned primary-sample windows, N={N} bars (descriptive; overlapping windows are not independent)', fontsize=9)
            fig.tight_layout(); fig.savefig(f'{C.OUT}/heatmap_spearman_N{N}.png', dpi=130); plt.close(fig)
    pd.DataFrame(rows).to_csv(C.OUT + '/redundancy_pairs.csv', index=False); pd.DataFrame(per_ses).to_csv(C.OUT + '/redundancy_per_session.csv', index=False)
    pd.DataFrame(per_dte).to_csv(C.OUT + '/redundancy_by_dte.csv', index=False); pd.DataFrame(boot).to_csv(C.OUT + '/redundancy_session_bootstrap.csv', index=False)
    print('redundancy written')

if __name__ == '__main__': main()
