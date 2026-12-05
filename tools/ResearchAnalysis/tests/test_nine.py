import unittest, sys, os, json, copy, tempfile
sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..')); sys.path.insert(0, os.path.dirname(__file__))
import numpy as np, pandas as pd
from nsr import composite as K, artifact as A1, artifact2 as A2, enriched as EN
from tests_helpers import obs

def make_art(mutate=None):
    S = [f's{i}' for i in range(1, 8)]; bk = {'s1': 'DTE0', 's2': 'DTE2+', 's3': 'DTE2+', 's4': 'DTE1', 's5': 'DTE2+', 's6': 'DTE0', 's7': 'DTE2+'}
    inputs = {(mk, N): obs(S, bucket=bk, scale=1 + 0.1 * i, seed=i) for i, mk in enumerate(K.CORE9) for N in A2.WINDOWS}
    applied = {mk: ('pooled_dte' if mk in A2.POOLED else 'global') for mk in K.CORE9}
    refs = A1.build_references(inputs, A2.WINDOWS, K.CORE9, applied)
    body = {'methodology': {'id': A2.METHODOLOGY, 'metric_count': 9}, 'weights': {'composite_twelfths': dict(A2.COMPOSITE_TWELFTHS), 'futures_sixths': dict(A2.FUT_SIXTHS), 'options_sixths': dict(A2.OPT_SIXTHS)},
            'tanh_constant': A2.TANH, 'metrics': {mk: {'id': mk, 'score_input': A2.SCORE_INPUT.get(mk, 'ratio'), 'raw_unit': A2.UNITS[mk], 'sign_convention': A2.SIGN[mk], 'calibration': applied[mk]} for mk in K.CORE9},
            'calibration': {'windows_bars': list(A2.WINDOWS)}, 'sessions': S, 'references': refs, 'parent': {'artifact_id': 'market-state-calibration-17dev-v1', 'file_sha256': 'a' * 64, 'body_sha256': 'b' * 64}}
    if mutate: mutate(body)
    bj = A2.canonical(body); return {'schema': A2.SCHEMA, 'body_sha256': A2.sha_text(bj), 'body_json': bj}, S

class WeightsNine(unittest.TestCase):
    def test_exact_weights_and_families(self):
        self.assertEqual(sum(A2.COMPOSITE_TWELFTHS.values()), 12); self.assertAlmostEqual(sum(K.W_COMPOSITE9.values()), 1.0)
        for k, v in A2.COMPOSITE_TWELFTHS.items(): self.assertEqual(K.W_COMPOSITE9[k], v / 12)
        self.assertEqual(K.W_OPT9['o_enriched'] + K.W_OPT9['o_activity'], 1 / 3)            # traded flow third of the options score
        self.assertAlmostEqual(K.W_OPT9['o_ofi5'] + K.W_OPT9['o_md5'], 1 / 3); self.assertEqual(K.W_OPT9['o_greek'], 1 / 3)
        for k in K.W_FUT9: self.assertEqual(K.W_COMPOSITE9[k], K.W_FUT9[k] / 2)
    def test_futures_score_unchanged_by_ninth_metric(self):
        S = pd.DataFrame([dict(zip(K.CORE9, [10, -20, 30, 40, -50, 60, 70, -80, 90]))], dtype=float)
        f9, o9 = K.futures_options_scores(S, K.W_FUT9, K.W_OPT9); f8, _ = K.futures_options_scores(S.drop(columns='o_enriched'))
        self.assertEqual(float(f9.iloc[0]), float(f8.iloc[0]))
    def test_missing_enriched_makes_composite_unavailable_but_futures_stays(self):
        S = pd.DataFrame([{k: 25.0 for k in K.CORE9}]); S.loc[0, 'o_enriched'] = np.nan
        c = K.combine(S, K.W_COMPOSITE9).iloc[0]; self.assertTrue(c.isna().all())
        f, o = K.futures_options_scores(S, K.W_FUT9, K.W_OPT9); self.assertFalse(np.isnan(f.iloc[0])); self.assertTrue(np.isnan(o.iloc[0]))
    def test_all_positive_all_negative_and_mixed(self):
        P = pd.DataFrame([{k: 40.0 for k in K.CORE9}]); N = -P
        self.assertAlmostEqual(float(K.combine(P, K.W_COMPOSITE9).C.iloc[0]), 40.0); self.assertAlmostEqual(float(K.combine(N, K.W_COMPOSITE9).C.iloc[0]), -40.0)
        self.assertAlmostEqual(float(K.combine(P, K.W_COMPOSITE9).sign_consensus.iloc[0]), 100.0)
        M = P.copy(); M[['o_enriched', 'o_activity']] *= -1; c = K.combine(M, K.W_COMPOSITE9).iloc[0]
        self.assertAlmostEqual(c.C, 40 * (1 - 4 / 12)); self.assertAlmostEqual(c.sign_consensus, 100 * (1 - 2 / 12 * 2)); self.assertAlmostEqual(c.pressure, 40.0)

class Artifact2(unittest.TestCase):
    def ok(self): return make_art()
    def test_valid(self):
        a, S = self.ok(); A2.validate(a, set(S)); self.assertAlmostEqual(A2.reference_for(json.loads(a['body_json']), 'o_enriched', 10, 'DTE0'), A2.reference_for(json.loads(a['body_json']), 'o_enriched', 10, 'DTE2+'))
    def fails(self, mutate, regex):
        a, S = make_art(mutate)
        with self.assertRaisesRegex(A2.ArtifactError, regex): A2.validate(a, set(S))
    def test_metric_count(self): self.fails(lambda b: b['methodology'].update(metric_count=8), 'metric count')
    def test_eight_metric_artifact_rejected(self):
        def m(b):
            del b['metrics']['o_enriched']; del b['references']['o_enriched']
        self.fails(m, 'metric identities')
    def test_missing_enriched_references(self): self.fails(lambda b: b['references']['o_enriched'].pop('10'), 'missing window')
    def test_wrong_methodology(self): self.fails(lambda b: b['methodology'].update(id='market-state-composite-8m-v1'), 'methodology')
    def test_wrong_weights(self): self.fails(lambda b: b['weights']['composite_twelfths'].update(o_enriched=2), 'weights')
    def test_wrong_unit_or_sign(self):
        self.fails(lambda b: b['metrics']['f_md5'].update(raw_unit='ratio %'), 'unit or sign')
        self.fails(lambda b: b['metrics']['o_enriched'].update(sign_convention='inverted'), 'unit or sign')
    def test_wrong_calibration_assignment(self): self.fails(lambda b: b['metrics']['o_enriched'].update(calibration='pooled_dte'), 'calibration assignment')
    def test_invalid_reference(self):
        def m(b): b['references']['f_price']['5']['global_reference'] = 0.0
        self.fails(m, 'invalid global')
    def test_incorrect_dte_pooling(self):
        def m(b): b['references']['o_greek']['5']['dte']['DTE0']['pooling_weight'] = 0.9
        self.fails(m, 'pooling weight')
        def m2(b): b['references']['o_greek']['5']['dte']['DTE0']['pooled_reference'] *= 1.01
        self.fails(m2, 'pooled reference arithmetic')
    def test_unsupported_schema_and_tamper(self):
        a, S = self.ok(); b = copy.deepcopy(a); b['schema'] = 'nifty-market-state-calibration/1'
        with self.assertRaisesRegex(A2.ArtifactError, 'schema'): A2.validate(b, set(S))
        c = copy.deepcopy(a); c['body_json'] = c['body_json'].replace('"metric_count":9', '"metric_count":9 ')
        with self.assertRaisesRegex(A2.ArtifactError, 'hash'): A2.validate(c, set(S))
    def test_missing_parent_and_unauthorized_session(self):
        self.fails(lambda b: b['parent'].pop('body_sha256'), 'parent')
        a, S = self.ok()
        with self.assertRaisesRegex(A2.ArtifactError, 'unauthorized'): A2.validate(a, set(S[:3]))
    def test_v1_validator_rejects_v2_and_v2_rejects_v1(self):
        a, S = self.ok()
        with self.assertRaises(A1.ArtifactError): A1.validate(a)
        with self.assertRaises(A2.ArtifactError): A2.validate({'schema': A1.ARTIFACT_SCHEMA, 'body': {}, 'body_sha256': 'x'})

class EnrichedOracle(unittest.TestCase):
    def test_oracle_matches_hand_calculation_and_flow_complete_rule(self):
        t = tempfile.mkdtemp(); d = '2026-09-10'; os.makedirs(f'{t}/days/{d}')
        rows = []
        for tok, side in (('1', 'CE'), ('2', 'PE')):
            for b in range(1, 6):
                if tok == '2' and b == 3: continue                       # PE contract has a hole -> not flow complete
                rows.append({'bar_seq': b, 'token': tok, 'os2_enriched_buy': 10 * b, 'os2_enriched_sell': 4, 'os2_enriched_unknown': 1, 'os2_enriched_delta': 10 * b - 4})
        pd.DataFrame(rows).to_csv(f'{t}/days/{d}/nifty_{d}_option_contract_bars_long.csv', index=False)
        pd.DataFrame([{'bar_seq': 5, 'window_bars': 5, 'basket_ce_tokens': '1', 'basket_pe_tokens': '2', 'opt_enriched_dir_raw': '', 'opt_enriched_dir_num': '', 'opt_enriched_dir_den': '', 'window_eligible': 'false'}]).to_csv(f'{t}/days/{d}/nifty_{d}_rolling_windows_v3.csv', index=False)
        r = EN.day_oracle(t, d).iloc[0]
        self.assertEqual(r.n_enr_ce, 1); self.assertEqual(r.n_enr_pe, 0); self.assertTrue(np.isnan(r.o_raw)); self.assertEqual(r.enr_ratio_defined, 0)      # one side unusable: no direction
        pd.DataFrame([{'bar_seq': 5, 'window_bars': 3, 'basket_ce_tokens': '1', 'basket_pe_tokens': '2', 'opt_enriched_dir_raw': '', 'opt_enriched_dir_num': '', 'opt_enriched_dir_den': '', 'window_eligible': 'false'}]).to_csv(f'{t}/days/{d}/nifty_{d}_rolling_windows_v3.csv', index=False)
        r = EN.day_oracle(t, d).iloc[0]       # bars 3..5: PE hole at bar 3 -> still incomplete
        self.assertEqual(r.n_enr_pe, 0)
        pd.DataFrame([{'bar_seq': 5, 'window_bars': 2, 'basket_ce_tokens': '1', 'basket_pe_tokens': '2', 'opt_enriched_dir_raw': '', 'opt_enriched_dir_num': '', 'opt_enriched_dir_den': '', 'window_eligible': 'false'}]).to_csv(f'{t}/days/{d}/nifty_{d}_rolling_windows_v3.csv', index=False)
        r = EN.day_oracle(t, d).iloc[0]       # bars 4..5 both complete
        ce, pe = (40 - 4) + (50 - 4), (40 - 4) + (50 - 4); self.assertEqual(r.o_raw, ce - pe); self.assertEqual(r.o_den, 2 * ((40 + 4 + 1) + (50 + 4 + 1))); self.assertEqual(r.enr_ratio_defined, 1)

if __name__ == '__main__': unittest.main()
