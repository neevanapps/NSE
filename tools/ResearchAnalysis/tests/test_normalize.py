import unittest, sys, os
sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..'))
import numpy as np
from nsr import normalize as N

class NormalizationContract(unittest.TestCase):
    def cal(self): return N.calibrate(np.concatenate([np.linspace(-10, 10, 201), np.zeros(10)]))
    def test_zero_stays_zero_for_every_method(self):
        c = self.cal()
        for f in N.METHODS.values(): self.assertEqual(float(f(np.array([0.0]), c)[0]), 0.0)
    def test_sign_is_preserved_and_odd_symmetry(self):
        c = self.cal(); x = np.array([0.5, 2.0, 7.0])
        for f in N.METHODS.values():
            a, b = f(x, c), f(-x, c)
            self.assertTrue(np.all(np.sign(a) == 1)); self.assertTrue(np.allclose(a, -b))
    def test_missing_stays_missing_never_zero(self):
        c = self.cal()
        for f in N.METHODS.values(): self.assertTrue(np.isnan(f(np.array([np.nan]), c)[0]))
    def test_invalid_calibration_is_unavailable_not_zero(self):
        for f in N.METHODS.values():
            self.assertTrue(np.isnan(f(np.array([1.0]), None)[0]))
        self.assertIsNone(N.calibrate(np.zeros(500)))                      # all-zero history: no usable denominator
        self.assertIsNone(N.calibrate(np.arange(1, 20.0)))                 # fewer than the safeguard count of nonzero values
    def test_method_a_maps_q90_to_80_and_never_exceeds_100(self):
        c = self.cal(); self.assertAlmostEqual(float(N.method_a(np.array([c['q90']]), c)[0]), 80.0, places=6)
        self.assertLess(abs(float(N.method_a(np.array([1e9]), c)[0])), 100.0 + 1e-9)
    def test_method_c_clips(self):
        c = self.cal(); self.assertEqual(float(N.method_c(np.array([1e9]), c)[0]), 100.0); self.assertEqual(float(N.method_c(np.array([-1e9]), c)[0]), -100.0)
    def test_method_b_ties_use_mid_rank(self):
        x = np.array([1.0] * 40 + [2.0] * 40); c = N.calibrate(x)
        self.assertAlmostEqual(float(N.method_b(np.array([1.0]), c)[0]), 25.0)   # mid-rank of the lower tie block among 80
        self.assertAlmostEqual(float(N.method_b(np.array([2.0]), c)[0]), 75.0)
    def test_no_mean_centering(self):
        c = N.calibrate(np.abs(np.random.default_rng(1).normal(5, 1, 500)))      # strongly positive history
        self.assertLess(float(N.method_a(np.array([-3.0]), c)[0]), 0)            # a negative raw value stays negative
    def test_calibration_is_a_pure_function_of_the_values_passed_in(self):
        prior = np.random.default_rng(2).normal(0, 1, 400)
        a = N.method_a(np.array([1.0]), N.calibrate(prior))[0]
        self.assertEqual(a, N.method_a(np.array([1.0]), N.calibrate(prior.copy()))[0])
        self.assertNotEqual(a, N.method_a(np.array([1.0]), N.calibrate(np.concatenate([prior, np.full(400, 50.0)])))[0])   # later data only matters if the caller passes it

if __name__ == '__main__': unittest.main()
