import unittest, sys, os
sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..'))
from nsr import eligibility as E

LO, HI = E.LO_UTC_S, E.CLOSE_UTC_S

def recs(*times): return list(times)

class ReceiptGapRule(unittest.TestCase):
    def test_six_second_gap_is_detected(self):
        g = E.receipt_gaps([LO + 10, LO + 11, LO + 17, LO + 18])
        self.assertEqual(g, [(LO + 11, LO + 17)])
    def test_exactly_five_seconds_is_not_a_gap_and_just_over_is(self):
        self.assertEqual(E.receipt_gaps([LO + 10, LO + 15.0]), [])
        self.assertEqual(len(E.receipt_gaps([LO + 10, LO + 15.001])), 1)
    def test_clean_data_has_no_gap_and_no_contaminated_bar(self):
        t = [LO + i * 0.5 for i in range(2000)]
        self.assertEqual(E.receipt_gaps(t), [])
        bars = [(i, LO + 100 * i, LO + 100 * (i + 1)) for i in range(1, 6)]
        self.assertEqual(E.classify_bars(bars, []), {})
    def test_gap_outside_the_session_is_ignored(self):
        self.assertEqual(E.receipt_gaps([LO - 100, LO - 50]), [])            # entirely before 09:15
        self.assertEqual(E.receipt_gaps([HI + 10, HI + 60]), [])             # entirely after 15:30

class BarClassification(unittest.TestCase):
    gaps = [(1000.0, 1006.0)]
    def cls(self, bs, be): return E.classify_bars([(1, bs, be)], self.gaps)
    def test_overlap_is_closed_interval(self):
        self.assertIn('gap_overlap', self.cls(990, 1000.0)[1])               # ends exactly at the gap start
        self.assertIn('gap_overlap', self.cls(1003, 1004)[1])                # inside
        self.assertIn('gap_overlap', self.cls(1006.0, 1010)[1])              # starts exactly when the gap ends
    def test_bar_wholly_before_gap_is_clean(self): self.assertEqual(self.cls(900, 999.9), {})
    def test_catch_up_boundary_one_second_inclusive(self):
        self.assertIn('catch_up', self.cls(1007.0, 1010)[1] if False else E.classify_bars([(1, 1006.5, 1010)], self.gaps)[1])
        self.assertIn('catch_up', E.classify_bars([(1, 1007.0, 1010)], self.gaps)[1])          # exactly 1 s after the gap ended
        self.assertEqual(E.classify_bars([(1, 1007.0001, 1010)], self.gaps), {})               # just beyond
    def test_after_close_is_unassessed(self):
        self.assertEqual(E.classify_bars([(1, HI - 5, HI + 1)], [])[1], {'after_1530'})
    def test_recorded_contamination_is_applied_without_any_gap(self):
        r = E.classify_bars([(5, 0, 1)], [], {'outage': (5,)})
        self.assertEqual(r[5], {E.RETRO_REASON})
        causal, retro, names = E.window_contamination(r, [3, 4, 5])
        self.assertEqual((causal, retro), (0, 1))
    def test_recorded_and_causal_are_not_double_counted_as_retrospective(self):
        r = E.classify_bars([(1, 995, 1001)], self.gaps, {'short_gap': (1,)})
        self.assertEqual(E.window_contamination(r, [1]), (1, 0, sorted(['gap_overlap', E.RETRO_REASON])))

class WindowPropagation(unittest.TestCase):
    def test_every_window_containing_the_bar_is_contaminated_and_none_other(self):
        reasons = {10: {'gap_overlap'}}
        for n in (1, 3, 5, 10, 20):
            for end in range(1, 60):
                seqs = list(range(max(1, end - n + 1), end + 1))
                causal, _, _ = E.window_contamination(reasons, seqs)
                self.assertEqual(causal > 0, end - n + 1 <= 10 <= end, (n, end))
    def test_sequences_are_never_compressed(self):
        reasons = {10: {'gap_overlap'}}
        seqs = list(range(8, 13))          # window of 5 bars around the bad one keeps all five original bars
        self.assertEqual(len(seqs), 5); self.assertEqual(E.window_contamination(reasons, seqs)[0], 1)
    def test_cumulative_support_helper(self):
        import numpy as np
        bad = np.cumsum(np.array([0, 0, 0, 1, 0, 0], dtype=int))  # bar 3 unsupported
        self.assertTrue(E.all_bars_ok(bad, 4, 5)); self.assertFalse(E.all_bars_ok(bad, 2, 4))

if __name__ == '__main__': unittest.main()
