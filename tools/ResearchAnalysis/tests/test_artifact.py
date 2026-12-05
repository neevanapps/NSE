import unittest, sys, os, copy
sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..')); sys.path.insert(0, os.path.dirname(__file__))
import numpy as np, pandas as pd
from nsr import artifact as A, composite as K
from tests_helpers import obs

def make():
    S = [f's{i}' for i in range(1, 7)]; bk = {'s1': 'DTE0', 's2': 'DTE2+', 's3': 'DTE2+', 's4': 'DTE1', 's5': 'DTE2+', 's6': 'DTE0'}
    inputs = {(mk, N): obs(S, bucket=bk, scale=1 + 0.1 * i, seed=i) for i, mk in enumerate(('f_price', 'o_greek')) for N in (5,)}
    refs = A.build_references(inputs, (5,), ('f_price', 'o_greek'), {'f_price': 'global', 'o_greek': 'pooled_dte'})
    body = {'metrics': {}, 'dataset': {}, 'eligibility_mask': {}, 'calibration': {}, 'sessions': S, 'references': refs}
    return {'schema': A.ARTIFACT_SCHEMA, 'body_sha256': A.body_hash(body), 'body': body}, inputs

class Artifact(unittest.TestCase):
    def test_valid_artifact_passes_and_reference_matches_sequential_logic(self):
        art, inputs = make(); A.validate(art, set(art['body']['sessions']))
        d = inputs[('o_greek', 5)]; g = K.reference_q90(d.x, d.date); sb = d[d.dte_bucket == 'DTE0']; rb = K.reference_q90(sb.x, sb.date); w = sb.date.nunique() / d.date.nunique()
        self.assertAlmostEqual(A.reference_for(art, 'o_greek', 5, 'DTE0'), w * rb + (1 - w) * g)
        self.assertAlmostEqual(A.reference_for(art, 'f_price', 5, 'DTE1'), K.reference_q90(inputs[('f_price', 5)].x, inputs[('f_price', 5)].date))
    def test_tampering_is_detected(self):
        art, _ = make(); art['body']['references']['f_price']['5']['global_reference'] = 99.0
        with self.assertRaisesRegex(A.ArtifactError, 'hash'): A.validate(art)
    def test_wrong_schema_unknown_metric_and_bucket_fail_closed(self):
        art, _ = make(); bad = copy.deepcopy(art); bad['schema'] = 'x'
        with self.assertRaisesRegex(A.ArtifactError, 'schema'): A.validate(bad)
        with self.assertRaises(A.ArtifactError): A.reference_for(art, 'o_md5', 5, 'DTE0')
        with self.assertRaises(A.ArtifactError): A.reference_for(art, 'o_greek', 5, 'DTE9')
        with self.assertRaises(A.ArtifactError): A.reference_for(art, 'f_price', 7, 'DTE0')
    def test_unauthorized_calibration_session_refused(self):
        art, _ = make()
        with self.assertRaisesRegex(A.ArtifactError, 'unauthorized'): A.validate(art, {'s1', 's2'})
    def test_nonpositive_reference_refused(self):
        art, _ = make(); art['body']['references']['f_price']['5']['global_reference'] = 0.0; art['body_sha256'] = A.body_hash(art['body'])
        with self.assertRaisesRegex(A.ArtifactError, 'invalid global'): A.validate(art)
    def test_pooling_weight_is_bucket_sessions_over_all(self):
        art, _ = make(); e = art['body']['references']['o_greek']['5']['dte']['DTE2+']; self.assertAlmostEqual(e['pooling_weight'], 3 / 6)
        e['pooling_weight'] = 0.9; art['body_sha256'] = A.body_hash(art['body'])
        with self.assertRaisesRegex(A.ArtifactError, 'pooling weight'): A.validate(art)

if __name__ == '__main__': unittest.main()
