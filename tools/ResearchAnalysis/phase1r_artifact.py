"""Build the versioned calibration artifact from all authorized development sessions (research use; the live shadow reads this file and never recalibrates)."""
import os, sys, json, hashlib, subprocess, datetime, numpy as np, pandas as pd
sys.path.insert(0, os.path.dirname(__file__))
from nsr import config as C, eligibility as E, composite as K, artifact as A
from nsr.loader import load_research_dataset, _sha

def main():
    ds = load_research_dataset(C.DATASET, C.MASK, C.REGISTRY, C.MANIFEST_DEV); df = ds.df
    applied = {mk: ('pooled_dte' if mk in K.POOLED_METRICS else 'global') for mk in K.CORE}
    inputs = {}
    for mk in K.CORE:
        for N in (5, 10, 20):
            m = (df.window_bars == N) & ds.sample(mk, True, 'raw'); d = df[m][['date', 'dte_bucket']].copy(); d['x'] = ds.score_input(mk, 'raw')[m]; inputs[(mk, N)] = d
    refs = A.build_references(inputs, (5, 10, 20), K.CORE, applied)
    sign = {'f_price': 'positive = futures price displacement up', 'f_enriched': 'positive = net enriched buy volume', 'f_ofi5': 'positive = net bid-side queue addition / ask-side removal (buy pressure), raw production sign',
            'f_md5': 'RAW production sign: positive = the bid side holds more top-5 quantity (bid-heavy); NOT the Dashboard display inversion', 'o_greek': 'CE delta change - PE delta change (percentage points of the start |delta|), production sign',
            'o_activity': 'CE traded-quantity rate - PE traded-quantity rate; carries NO aggressor direction', 'o_ofi5': 'CE net OFI5 - PE net OFI5 over combined gross; positive = more CE buy pressure than PE',
            'o_md5': 'RAW production sign: CE mean MicroDev5 - PE mean MicroDev5 (price units); positive = CE side more bid-heavy than PE; NOT inverted'}
    unit = {'f_price': 'ratio %', 'f_enriched': 'ratio %', 'f_ofi5': 'ratio %', 'f_md5': 'price units (rupees) per event', 'o_greek': 'percentage points', 'o_activity': 'ratio % of CE+PE rate', 'o_ofi5': 'ratio %', 'o_md5': 'price units (rupees) per event'}
    prov = ds.provenance
    body = {'metrics': {mk: {'id': mk, 'name': C.NAMES[mk], 'family': E.METRICS[mk][1], 'scope': E.METRICS[mk][2], 'rolling_column_prefix': E.METRICS[mk][0], 'score_input': ('raw column' if mk in E.RAW_ONLY else 'num/den*100'), 'raw_unit': unit[mk], 'sign_convention': sign[mk]} for mk in K.CORE},
            'score_formula': A.FORMULA, 'tanh_constant': 1.09861228866811,
            'weights': {'composite': K.W_COMPOSITE, 'futures_score': K.W_FUT, 'options_score': K.W_OPT, 'pressure': 'sum(w*abs(S))', 'magnitude_agreement': '100*abs(C)/Pressure; unavailable when Pressure = 0', 'sign_consensus': '100*abs(sum(w*sign(S)))'},
            'calibration': {'method': 'session-weighted Q90(|x|)', 'version': K.CALIBRATION_VERSION, 'pooling_rule': K.POOLING_RULE, 'min_nonzero_observations': 30, 'windows_bars': [5, 10, 20], 'bar_definition': 'Fixed13650', 'sample': 'research strict no-multi-bar-event set, constituents fully supported, integrity eligible (mask v2)'},
            'dataset': {'manifest_sha256': prov['dataset']['manifest_sha256'], 'git_commit': prov['dataset']['git_commit'], 'exported_at_utc': prov['dataset']['exported_at_utc']},
            'eligibility_mask': {'sha256': prov['mask']['sha256'], 'schema': prov['schema'], 'rule_version': prov['rule_version']},
            'sessions': list(ds.sessions), 'references': refs}
    art = {'schema': A.ARTIFACT_SCHEMA, 'artifact_id': 'market-state-calibration-17dev-v1', 'created_utc': datetime.datetime.now(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ'),
           'status': 'PROPOSED - pending owner review; fixed before a live session starts; new sessions are never incorporated automatically',
           'research_code_head': subprocess.run(['git', 'rev-parse', 'HEAD'], capture_output=True, text=True, cwd=os.path.dirname(__file__)).stdout.strip(), 'research_code_state': 'working tree with uncommitted Phase 1 refinement changes',
           'body_sha256': A.body_hash(body), 'body': body}
    auth = json.load(open(C.REGISTRY, encoding='utf-8')); A.validate(art)
    p = C.OUT_R + '/calibration_reference_v1.json'; json.dump(art, open(p, 'w', encoding='utf-8'), indent=1)
    rows = []
    for mk, w in refs.items():
        for N, r in w.items():
            for b, e in r['dte'].items(): rows.append({'metric': mk, 'window': N, 'applied': r['applied_calibration'], 'global_ref': r['global_reference'], 'dte_bucket': b, 'bucket_sessions': e['session_count'], 'bucket_ref': e['reference'], 'weight': e['pooling_weight'], 'pooled_ref': e['pooled_reference'], 'sessions_total': r['session_count'], 'observations': r['observations']})
    pd.DataFrame(rows).to_csv(C.OUT_R + '/calibration_reference_v1_table.csv', index=False); print('artifact', p, art['body_sha256'][:12]); print(pd.DataFrame(rows).round(4).query('window==10').to_string())

if __name__ == '__main__': main()
