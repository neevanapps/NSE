import unittest, sys, os
sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..')); sys.path.insert(0, os.path.dirname(__file__))
import numpy as np, pandas as pd
from nsr import composite as K, eligibility as E
from nsr.loader import ResearchDataset

from tests_helpers import obs

class Weights(unittest.TestCase):
    def test_weights_sum_to_one_and_family_split(self):
        self.assertAlmostEqual(sum(K.W_COMPOSITE.values()), 1.0); self.assertAlmostEqual(sum(K.W_FUT.values()), 1.0); self.assertAlmostEqual(sum(K.W_OPT.values()), 1.0)
        self.assertAlmostEqual(sum(K.W_COMPOSITE_NO_ACTIVITY.values()), 1.0); self.assertAlmostEqual(sum(K.W_OPT_NO_ACTIVITY.values()), 1.0)
        fam = {'price': K.W_COMPOSITE['f_price'] + K.W_COMPOSITE['o_greek'], 'flow': K.W_COMPOSITE['f_enriched'] + K.W_COMPOSITE['o_activity'], 'book': sum(K.W_COMPOSITE[k] for k in ('f_ofi5', 'f_md5', 'o_ofi5', 'o_md5'))}
        for v in fam.values(): self.assertAlmostEqual(v, 1 / 3)
        nf = K.W_COMPOSITE_NO_ACTIVITY; self.assertAlmostEqual(nf['f_price'] + nf['o_greek'], 1 / 3); self.assertAlmostEqual(nf['f_enriched'], 1 / 3); self.assertAlmostEqual(sum(nf[k] for k in ('f_ofi5', 'f_md5', 'o_ofi5', 'o_md5')), 1 / 3)
    def test_overall_is_mean_of_futures_and_options(self):
        S = pd.DataFrame([dict(zip(K.CORE, [10, 20, -30, 40, 50, -60, 70, -80]))], dtype=float)
        f, o = K.futures_options_scores(S); c = K.combine(S, K.W_COMPOSITE)
        self.assertAlmostEqual(float(c.C.iloc[0]), float((f.iloc[0] + o.iloc[0]) / 2))

class Measures(unittest.TestCase):
    def test_hand_computed_case(self):
        S = pd.DataFrame([{'f_price': 60, 'f_enriched': 60, 'f_ofi5': -30, 'f_md5': 30, 'o_greek': 60, 'o_activity': -60, 'o_ofi5': 30, 'o_md5': -30}], dtype=float)
        c = K.combine(S, K.W_COMPOSITE).iloc[0]; w = K.W_COMPOSITE
        C = sum(w[k] * S[k].iloc[0] for k in w); P = sum(w[k] * abs(S[k].iloc[0]) for k in w); sc = abs(sum(w[k] * np.sign(S[k].iloc[0]) for k in w)) * 100
        self.assertAlmostEqual(c.C, C); self.assertAlmostEqual(c.pressure, P); self.assertAlmostEqual(c.magnitude_agreement, 100 * abs(C) / P); self.assertAlmostEqual(c.sign_consensus, sc)
    def test_all_same_sign_gives_full_agreement(self):
        S = pd.DataFrame([{k: 25.0 for k in K.CORE}]); c = K.combine(S, K.W_COMPOSITE).iloc[0]
        self.assertAlmostEqual(c.magnitude_agreement, 100.0); self.assertAlmostEqual(c.sign_consensus, 100.0)
    def test_zero_pressure_is_unavailable_not_zero(self):
        S = pd.DataFrame([{k: 0.0 for k in K.CORE}]); c = K.combine(S, K.W_COMPOSITE).iloc[0]
        self.assertTrue(np.isnan(c.magnitude_agreement)); self.assertEqual(c.C, 0.0); self.assertEqual(c.pressure, 0.0); self.assertEqual(c.sign_consensus, 0.0)
    def test_missing_metric_makes_composite_unavailable_without_renormalizing(self):
        S = pd.DataFrame([{k: 30.0 for k in K.CORE}]); S.loc[0, 'o_activity'] = np.nan; c = K.combine(S, K.W_COMPOSITE).iloc[0]
        self.assertTrue(c.isna().all())
        f, o = K.futures_options_scores(S); self.assertFalse(np.isnan(f.iloc[0])); self.assertTrue(np.isnan(o.iloc[0]))   # standalone futures diagnostic stays available
    def test_sign_flip_of_two_metrics_changes_composite_by_their_weight(self):
        S = pd.DataFrame([{k: 40.0 for k in K.CORE}]); T = S.copy(); T[['f_md5', 'o_md5']] *= -1
        d = float(K.combine(S, K.W_COMPOSITE).C.iloc[0] - K.combine(T, K.W_COMPOSITE).C.iloc[0]); self.assertAlmostEqual(d, 2 * 40 * (K.W_COMPOSITE['f_md5'] + K.W_COMPOSITE['o_md5']))

class Calibration(unittest.TestCase):
    S = ['s1', 's2', 's3', 's4', 's5']
    def test_first_session_unavailable_never_zero(self):
        r = K.sequential_scores(obs(self.S), 'global'); self.assertTrue(r[r.date == 's1'].S.isna().all()); self.assertTrue(r[r.date != 's1'].S.notna().all())
    def test_reference_uses_only_earlier_sessions(self):
        a = obs(self.S); b = a.copy(); b.loc[b.date == 's5', 'x'] *= 1000      # change the LAST session
        ra, rb = K.sequential_scores(a, 'global'), K.sequential_scores(b, 'global')
        for s in ('s1', 's2', 's3', 's4'): self.assertTrue(np.array_equal(ra[ra.date == s].S.to_numpy(), rb[rb.date == s].S.to_numpy(), equal_nan=True))
        b2 = a.copy(); b2.loc[b2.date == 's1', 'x'] *= 1000                     # change the FIRST session: later references change
        self.assertFalse(np.allclose(ra[ra.date == 's3'].S, K.sequential_scores(b2, 'global').query("date=='s3'").S))
    def test_pooled_uses_only_earlier_sessions_and_formula(self):
        bk = {'s1': 'DTE0', 's2': 'DTE2+', 's3': 'DTE2+', 's4': 'DTE0', 's5': 'DTE2+'}; d = obs(self.S, bucket=bk, scale=2.0)
        r = K.sequential_scores(d, 'pooled'); cur = r[r.date == 's4'].iloc[0]; prior = d[d.date.isin(['s1', 's2', 's3'])]
        g = K.reference_q90(prior.x, prior.date); pb = prior[prior.dte_bucket == 'DTE0']; rb = K.reference_q90(pb.x, pb.date); w = 1 / 3
        self.assertAlmostEqual(cur.ref, w * rb + (1 - w) * g); self.assertEqual(cur.ref_source, 'pooled')
        b = r[r.date == 's2'].iloc[0]; self.assertEqual(b.ref_source, 'global_no_bucket_reference')     # DTE2+ has no earlier session at s2: documented fallback to the global reference
    def test_score_formula_zero_sign_missing(self):
        s = K.squash(np.array([0.0, 5.0, -5.0, np.nan]), 5.0)
        self.assertEqual(s[0], 0.0); self.assertAlmostEqual(s[1], 80.0, places=6); self.assertAlmostEqual(s[2], -80.0, places=6); self.assertTrue(np.isnan(s[3]))
        self.assertTrue(np.isnan(K.squash(np.array([1.0]), None)[0])); self.assertTrue(np.isnan(K.squash(np.array([1.0]), 0.0)[0]))
    def test_never_centred(self):
        d = obs(self.S); d['x'] = d.x.abs() + 5          # all positive
        r = K.sequential_scores(d, 'global'); self.assertTrue((r[r.date != 's1'].S > 0).all())

class LoaderVariants(unittest.TestCase):
    def ds(self):
        df = pd.DataFrame({'date': 'd', 'bar_seq': [1, 2], 'window_bars': 5, 'integrity_eligible': 1, 'lump_free': 1, 'sup_o_md5': 1, 'opt_microdev5_dir_raw': [0.01, -0.02], 'opt_microdev5_dir_num': [0.4, -0.2], 'opt_microdev5_dir_den': [1.0, 1.0]})
        return ResearchDataset(df, {}, ['d'])
    def test_raw_convention_and_tob_variant(self):
        d = self.ds(); self.assertEqual(d.score_input('o_md5', 'raw').tolist(), [0.01, -0.02]); self.assertEqual(d.score_input('o_md5', 'display').tolist(), [-0.01, 0.02])
        self.assertEqual(d.score_input('o_md5_tob', 'raw').round(6).tolist(), [40.0, -20.0]); self.assertEqual(d.score_input('o_md5_tob', 'display').round(6).tolist(), [40.0, -20.0])
        self.assertEqual(d.sample('o_md5_tob', True, 'raw').tolist(), [True, True])

if __name__ == '__main__': unittest.main()
