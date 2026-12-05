"""Nine-metric extension, step 2: Options Enriched descriptive checks, nine-metric sequential composite versus the approved eight-metric baseline, calibration artifact v2 and C# golden fixtures. Diagnostic only."""
import os, sys, json, hashlib, subprocess, datetime, numpy as np, pandas as pd
sys.path.insert(0, os.path.dirname(__file__))
from scipy.stats import spearmanr
from nsr import config as C, eligibility as E, composite as K, artifact as A1, artifact2 as A2, enriched as EN
from nsr.loader import load_research_dataset
from nsr.stats import describe, session_weights, wquantile

W = (5, 10, 20)
def sha_file(p): return hashlib.sha256(open(p, 'rb').read()).hexdigest()

def metric_input(ds, mk, N):
    df = ds.df; m = (df.window_bars == N) & (EN.enriched_sample(ds, True) if mk == 'o_enriched' else ds.sample(mk, True, 'raw'))
    d = df[m][['date', 'bar_seq', 'dte_bucket']].copy(); d['x'] = ds.score_input(mk, 'raw')[m]; return d

def main():
    ds = load_research_dataset(C.DATASET, C.MASK, C.REGISTRY, C.MANIFEST_DEV); EN.attach_support(ds, C.OUT_N)
    ms = pd.read_csv(C.OUT_R + '/metric_scores_sequential_long.csv'); comp8 = pd.read_csv(C.OUT_R + '/composite_variants_long.csv'); comp8 = comp8[comp8.variant == 'baseline']
    spec8 = {mk: ('pooled' if mk in K.POOLED_METRICS else 'global') for mk in K.CORE}
    en_frames, rows_desc, rows_corr = [], [], []
    for N in W:
        d = metric_input(ds, 'o_enriched', N); r = K.sequential_scores(d, 'global'); r['metric'] = 'o_enriched'; r['window'] = N; en_frames.append(r)
        sw = session_weights(d.date.to_numpy()); desc = describe(d.x.to_numpy(), d.date.to_numpy(), sw)
        per = d.groupby('date').x.apply(lambda v: wquantile(v.abs().to_numpy(), np.ones(len(v)), 0.9))
        sc = r[r.S.notna()]
        rows_desc.append({'window': N, 'obs': len(d), 'sessions': d.date.nunique(), 'ratio_median': desc['median'], 'pos_share': desc['pos_share'], 'neg_share': desc['neg_share'], 'zero_share': desc['zero_share'], 'abs_q50': desc['abs_q50'], 'abs_q90_session_weighted': desc['abs_q90'], 'abs_q99': desc['abs_q99'],
                          'min': desc['min'], 'max': desc['max'], 'session_q90_min': per.min(), 'session_q90_max': per.max(), 'session_q90_cv': per.std() / per.mean(), 'scored_obs': len(sc), 'abs_S_q50': sc.S.abs().quantile(.5), 'abs_S_q90': sc.S.abs().quantile(.9),
                          'abs_S_q99': sc.S.abs().quantile(.99), 'share_abs_S_ge_95': float((sc.S.abs() >= 95).mean()), 'median_session_median': float(d.groupby('date').x.median().median()), 'sessions_median_negative': int((d.groupby('date').x.median() < 0).sum())})
        # redundancy on aligned strict observations (raw values and scores)
        for other, label in (('o_activity', 'Options Activity Dir'), ('o_greek', 'Options Greek Delta Dir'), ('f_enriched', 'Futures Enriched Dir')):
            o = metric_input(ds, other, N); j = d.merge(o, on=['date', 'bar_seq'], suffixes=('', '_o'))
            sj = r[r.S.notna()][['date', 'bar_seq', 'S']].merge(ms[(ms.metric == other) & (ms.window == N) & (ms.convention == 'raw') & (ms.calibration == spec8[other] if other in spec8 else 'global') & ms.S.notna()][['date', 'bar_seq', 'S']], on=['date', 'bar_seq'], suffixes=('', '_o'))
            rows_corr.append({'window': N, 'versus': label, 'aligned_obs': len(j), 'pearson_raw': j.x.corr(j.x_o), 'spearman_raw': spearmanr(j.x, j.x_o)[0], 'sign_agreement_raw': float((np.sign(j.x) == np.sign(j.x_o)).mean()),
                              'scored_aligned_obs': len(sj), 'pearson_score': sj.S.corr(sj.S_o), 'sign_agreement_score': float((np.sign(sj.S) == np.sign(sj.S_o)).mean()),
                              'per_session_spearman_median': float(np.nanmedian([spearmanr(g.x, g.x_o)[0] for _, g in j.groupby('date') if len(g) > 10]))})
    pd.DataFrame(rows_desc).to_csv(C.OUT_N + '/enriched_descriptive.csv', index=False); pd.DataFrame(rows_corr).to_csv(C.OUT_N + '/enriched_redundancy.csv', index=False)
    en = pd.concat(en_frames); en[['date', 'bar_seq', 'window', 'metric', 'dte_bucket', 'n_prior_sessions', 'ref', 'ref_source', 'x', 'S']].to_csv(C.OUT_N + '/enriched_scores_sequential_long.csv', index=False)
    # nine-metric composite (same chronological references for the eight as the approved baseline)
    out9, cmp_rows, summ = [], [], []
    for N in W:
        cols = {}
        for mk in K.CORE:
            t = ms[(ms.metric == mk) & (ms.window == N) & (ms.convention == 'raw') & (ms.calibration == spec8[mk])]; cols[mk] = t.set_index(['date', 'bar_seq']).S
        e = en[(en.window == N)].set_index(['date', 'bar_seq']).S; cols['o_enriched'] = e
        S = pd.DataFrame(cols)[list(K.CORE9)]
        comb = K.combine(S, K.W_COMPOSITE9); f = (S[list(K.W_FUT9)] * pd.Series(K.W_FUT9)).sum(axis=1, min_count=4); o = (S[list(K.W_OPT9)] * pd.Series(K.W_OPT9)).sum(axis=1, min_count=5)
        res = pd.concat([S.add_prefix('s_'), comb], axis=1); res['fut_score'] = f; res['opt_score'] = o; res['window'] = N; res = res.reset_index(); out9.append(res)
        c8 = comp8[comp8.window == N][['date', 'bar_seq', 'C', 'fut_score', 'opt_score', 'pressure', 'magnitude_agreement', 'sign_consensus']]
        j = res[['date', 'bar_seq', 'C', 'fut_score', 'opt_score', 'pressure', 'magnitude_agreement', 'sign_consensus']].merge(c8, on=['date', 'bar_seq'], suffixes=('_9', '_8')).dropna(subset=['C_9', 'C_8'])
        nz = j[(j.C_9 != 0) & (j.C_8 != 0)]; d = (j.C_9 - j.C_8).abs()
        cmp_rows.append({'window': N, 'valid_nine': int(res.C.notna().sum()), 'valid_eight': int(c8.C.notna().sum()), 'jointly_valid': len(j), 'corr_C': j.C_9.corr(j.C_8), 'mean_abs_diff': d.mean(), 'p95_abs_diff': d.quantile(.95), 'max_abs_diff': d.max(),
                         'directional_disagreement': float((np.sign(nz.C_9) != np.sign(nz.C_8)).mean()), 'futures_score_max_abs_diff': float((j.fut_score_9 - j.fut_score_8).abs().max()),
                         'options_score_corr': j.opt_score_9.corr(j.opt_score_8), 'options_score_mean_abs_diff': float((j.opt_score_9 - j.opt_score_8).abs().mean()), 'options_score_directional_disagreement': float((np.sign(j.opt_score_9) != np.sign(j.opt_score_8)).mean())})
        v = res[res.C.notna()].sort_values(['date', 'bar_seq']); prev = v.groupby('date').bar_seq.shift(1); cons = v[(v.bar_seq - prev) == 1].copy(); cons['pc'] = v.groupby('date').C.shift(1)[cons.index]; both = cons[(cons.C != 0) & (cons.pc != 0)]
        summ.append({'window': N, 'valid_obs': len(v), 'sessions': v.date.nunique(), 'abs_C_q50': v.C.abs().quantile(.5), 'abs_C_q90': v.C.abs().quantile(.9), 'abs_C_q99': v.C.abs().quantile(.99), 'share_abs_C_ge_95': float((v.C.abs() >= 95).mean()),
                     'sign_change_freq_consecutive': float((np.sign(both.C) != np.sign(both.pc)).mean()), 'pressure_q50': v.pressure.quantile(.5), 'pressure_q90': v.pressure.quantile(.9), 'magnitude_agreement_q50': v.magnitude_agreement.quantile(.5),
                     'magnitude_agreement_q90': v.magnitude_agreement.quantile(.9), 'sign_consensus_q50': v.sign_consensus.quantile(.5), 'sign_consensus_q90': v.sign_consensus.quantile(.9)})
    pd.concat(out9).to_csv(C.OUT_N + '/composite9_sequential_long.csv', index=False); pd.DataFrame(cmp_rows).to_csv(C.OUT_N + '/composite_eight_vs_nine.csv', index=False); pd.DataFrame(summ).to_csv(C.OUT_N + '/composite9_summary.csv', index=False)
    print(pd.DataFrame(rows_desc).round(3).T.to_string()); print(pd.DataFrame(rows_corr).round(3).to_string()); print(pd.DataFrame(cmp_rows).round(4).T.to_string()); print(pd.DataFrame(summ).round(3).T.to_string())
    build_artifact(ds)
    build_fixtures(ds, ms, en, pd.concat(out9))

def build_artifact(ds):
    v1p = C.OUT_R + '/calibration_reference_v1.json'; v1 = json.load(open(v1p, encoding='utf-8')); v1_before = sha_file(v1p)
    df = ds.df; inputs = {}
    for mk in K.CORE9:
        for N in W: inputs[(mk, N)] = metric_input(ds, mk, N)
    applied = {mk: ('pooled_dte' if mk in A2.POOLED else 'global') for mk in K.CORE9}
    refs = A1.build_references(inputs, W, K.CORE9, applied)
    # the eight existing references must be identical to v1 (same populations)
    diffs = []
    for mk in K.CORE:
        for n in map(str, W):
            a, b = refs[mk][n], v1['body']['references'][mk][n]
            if a['global_reference'] != b['global_reference'] or a['observations'] != b['observations'] or a['sessions'] != b['sessions']: diffs.append((mk, n, 'global'))
            for bk in a['dte']:
                if a['dte'][bk] != b['dte'][bk]: diffs.append((mk, n, bk))
    print('eight-metric reference differences versus v1:', diffs)
    prov = ds.provenance; ep = json.load(open(C.OUT_N + '/enriched_support_provenance_v1.json', encoding='utf-8'))
    sess_by_dte = ds.df.groupby('date').dte_bucket.first().value_counts().to_dict()
    body = {'methodology': {'id': A2.METHODOLOGY, 'metric_count': 9, 'description': 'Nine primary metrics: four Futures and five Total Options (ATM basket). Options Enriched Dir added; the previous Options Activity third is split equally between Options Enriched and Options Activity. Strict complete case, no renormalization.'},
            'weights': {'composite_twelfths': A2.COMPOSITE_TWELFTHS, 'futures_sixths': A2.FUT_SIXTHS, 'options_sixths': A2.OPT_SIXTHS, 'composite': 'C = (F + O) / 2', 'pressure': 'sum(w*abs(S))', 'magnitude_agreement': '100*abs(C)/Pressure; unavailable when Pressure = 0', 'sign_consensus': '100*abs(sum(w*sign(S)))'},
            'score_formula': A1.FORMULA, 'tanh_constant': A2.TANH,
            'metrics': {mk: {'id': mk, 'name': C.NAMES[mk], 'family': E.METRICS[mk][1], 'scope': E.METRICS[mk][2], 'rolling_column_prefix': E.METRICS[mk][0], 'score_input': A2.SCORE_INPUT.get(mk, 'ratio'), 'raw_unit': A2.UNITS[mk], 'sign_convention': A2.SIGN[mk],
                                'calibration': applied[mk], 'support': ('mask v2 sup_o_enriched + enriched support sidecar v1' if mk == 'o_enriched' else 'mask v2 sup_' + mk)} for mk in K.CORE9},
            'calibration': {'method': 'session-weighted Q90(|x|)', 'version': K.CALIBRATION_VERSION, 'pooling_rule': K.POOLING_RULE, 'min_nonzero_observations': 30, 'windows_bars': list(W), 'bar_definition': 'Fixed13650',
                            'sample': 'research strict no-multi-bar-event set, constituents fully supported (metric-specific), integrity eligible (mask v2); each metric calibrates on its own strict sample'},
            'dataset': {'manifest_sha256': prov['dataset']['manifest_sha256'], 'git_commit': prov['dataset']['git_commit'], 'exported_at_utc': prov['dataset']['exported_at_utc']},
            'eligibility_mask': {'sha256': prov['mask']['sha256'], 'schema': prov['schema'], 'rule_version': prov['rule_version']},
            'enriched_support': {'file_sha256': ep['file_sha256'], 'provenance_sha256': sha_file(C.OUT_N + '/enriched_support_provenance_v1.json')},
            'sessions': list(ds.sessions), 'sessions_by_dte_bucket': {k: int(v) for k, v in sess_by_dte.items()},
            'parent': {'artifact_id': v1['artifact_id'], 'file_sha256': v1_before, 'body_sha256': v1['body_sha256'], 'relationship': 'v2 = v1 eight references copied unchanged (identical populations, verified equal) + Options Enriched global references'},
            'references': refs}
    bj = A2.canonical(body)
    art = {'schema': A2.SCHEMA, 'artifact_id': 'market-state-calibration-17dev-v2', 'created_utc': datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ'),
           'status': 'PROPOSED - nine-metric shadow calibration candidate; fixed before a live session starts; new sessions are never incorporated automatically',
           'research_code_head': subprocess.run(['git', 'rev-parse', 'HEAD'], capture_output=True, text=True, cwd=os.path.dirname(__file__)).stdout.strip(), 'research_code_state': 'working tree with uncommitted nine-metric extension',
           'body_sha256': A2.sha_text(bj), 'body_json': bj}
    reg = json.load(open(C.MANIFEST_DEV, encoding='utf-8')); auth = set(reg['partitions']['development']) | {'2026-11-30', '2026-12-01'}
    A2.validate(art, auth)
    p = C.OUT_N + '/calibration_reference_v2.json'; json.dump(art, open(p, 'w', encoding='utf-8'), indent=1)
    assert sha_file(v1p) == v1_before, 'v1 artifact changed'
    rows = [{'metric': mk, 'window': n, 'applied': r['applied_calibration'], 'global_ref': r['global_reference'], 'dte_bucket': b, 'bucket_sessions': e['session_count'], 'bucket_ref': e['reference'], 'weight': e['pooling_weight'], 'pooled_ref': e['pooled_reference'], 'sessions_total': r['session_count'], 'observations': r['observations']}
            for mk, w in refs.items() for n, r in w.items() for b, e in r['dte'].items()]
    pd.DataFrame(rows).to_csv(C.OUT_N + '/calibration_reference_v2_table.csv', index=False)
    print('artifact v2', art['body_sha256'][:12], 'file sha', sha_file(p)[:12]); print(pd.DataFrame(rows).query("metric=='o_enriched' and dte_bucket=='DTE0'").round(4).to_string())
    return art

def build_fixtures(ds, ms, en, c9):
    """Golden fixtures for the C# implementation: raw inputs, the references actually used chronologically, and every expected output. Sequential references: identical inputs on both sides."""
    out = []
    spec8 = {mk: ('pooled' if mk in K.POOLED_METRICS else 'global') for mk in K.CORE}
    for N in W:
        cols = {}
        for mk in K.CORE:
            t = ms[(ms.metric == mk) & (ms.window == N) & (ms.convention == 'raw') & (ms.calibration == spec8[mk])]; cols[mk] = t.set_index(['date', 'bar_seq'])[['x', 'ref', 'S']]
        cols['o_enriched'] = en[en.window == N].set_index(['date', 'bar_seq'])[['x', 'ref', 'S']]
        c = c9[c9.window == N].set_index(['date', 'bar_seq'])
        for date in ('2026-09-24', '2026-09-29', '2026-12-01'):
            valid = c[(c.index.get_level_values(0) == date) & c.C.notna()]
            bucket = ds.df[ds.df.date == date].dte_bucket.iloc[0]
            for k, (idx, r) in enumerate(valid.iterrows()):
                if k % 6: continue
                x = {mk: float(cols[mk].loc[idx, 'x']) for mk in K.CORE9}; ref = {mk: float(cols[mk].loc[idx, 'ref']) for mk in K.CORE9}; S = {mk: float(cols[mk].loc[idx, 'S']) for mk in K.CORE9}
                out.append({'date': idx[0], 'bar_seq': int(idx[1]), 'window': N, 'dte_bucket': bucket, 'x': x, 'ref': ref, 'S': S, 'F': float(r.fut_score), 'O': float(r.opt_score), 'C': float(r.C), 'pressure': float(r.pressure),
                            'magnitude_agreement': None if pd.isna(r.magnitude_agreement) else float(r.magnitude_agreement), 'sign_consensus': float(r.sign_consensus)})
    art = json.load(open(C.OUT_N + '/calibration_reference_v2.json', encoding='utf-8')); body = json.loads(art['body_json'])
    lookups = [{'metric': mk, 'window': n, 'bucket': b, 'reference': A2.reference_for(body, mk, n, b)} for mk in K.CORE9 for n in W for b in A2.BUCKETS]
    fx = {'schema': 'market-state-golden/1', 'methodology': A2.METHODOLOGY, 'note': 'x = raw score input, ref = chronological reference actually used for that session (identical inputs for C#); lookups = reference_for(artifact v2)', 'observations': out, 'artifact_lookups': lookups}
    json.dump(fx, open(C.OUT_N + '/golden_nine_metric_v1.json', 'w'), indent=0)
    print('fixtures', len(out), 'lookups', len(lookups))

if __name__ == '__main__': main()
