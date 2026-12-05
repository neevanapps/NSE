"""Synthetic-fixture tests for the tick-level study functions (no market data, no database)."""
import datetime as dt, math, os, sys, unittest
import numpy as np
import pandas as pd

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import nifty_research as nr  # noqa: E402
import test_nifty_research as base  # noqa: E402

S = 1_000_000  # one second in microseconds


def fut_series():
    t = np.array([0, 1, 2, 3, 10, 11, 20, 61, 62], dtype="int64") * S
    ltp = np.array([100, 101, 102, 103, 110, 111, 120, 130, 90], float)
    bid = ltp - 0.5
    ask = ltp + 0.5
    nan = np.full(len(t), np.nan)
    return nr.Series(t, ltp, bid, ask, nan, nan)


class T1_Responses(unittest.TestCase):
    def test_delay_entry_is_latest_print_not_interpolated(self):
        fs = fut_series()
        r = nr.tick_response(fs, 3 * S, 2.0, 5, 10_000 * S)          # t_e = 5 s -> latest print <= 5 s is the 3 s print (103)
        self.assertEqual(r[0], 103.0)
        self.assertEqual(r[1], 110.0)                                 # t_x = 10 s -> print at 10 s
        self.assertIn(r[0], set(fs.ltp))
        self.assertEqual(r[2], 5 * S)

    def test_earliest_is_first_print_strictly_after_signal(self):
        fs = fut_series()
        r = nr.tick_response(fs, 3 * S, "earliest", 8, 10_000 * S)
        self.assertEqual(r[0], 110.0)                                 # first print strictly after 3 s is at 10 s
        self.assertEqual(r[2], 10 * S)
        self.assertEqual(r[1], 111.0)                                 # t_x = 18 s -> latest print <= 18 s is the 11 s print
        # (the 20 s print is after 18 s; latest <= 18 s is 111)

    def test_no_lookahead_beyond_end_and_end_cutoff(self):
        fs = fut_series()
        r = nr.tick_response(fs, 3 * S, 0.5, 8, 10_000 * S)           # t_e=3.5 s, t_x=11.5 s: the 20 s spike and later prints are never used
        self.assertEqual(r[1], 111.0)
        self.assertIsNone(nr.tick_response(fs, 3 * S, 0.5, 8, 5 * S))  # response end beyond the session end is not scored

    def test_excursions_use_only_prints_after_entry(self):
        fs = fut_series()
        r = nr.tick_response(fs, 3 * S, 0.5, 60, 10_000 * S)          # entry 103 (latest <= 3.5 s), end = latest <= 63.5 s = 90
        self.assertEqual(r[0], 103.0)
        self.assertEqual(r[1], 90.0)
        self.assertEqual(r[4], 27.0)                                  # max 130 - 103
        self.assertEqual(r[5], 13.0)                                  # 103 - min(90)

    def test_mid_forward_fill_uses_observed_values_only(self):
        t = np.array([0, 1, 2], dtype="int64") * S
        bid = np.array([np.nan, 9.0, np.nan])
        ask = np.array([np.nan, 11.0, np.nan])
        s = nr.Series(t, np.array([1.0, 2.0, 3.0]), bid, ask, bid, ask)
        self.assertTrue(np.isnan(s.mid[0]))
        self.assertEqual(s.mid[1], 10.0)
        self.assertEqual(s.mid[2], 10.0)


class T2_Rule8AndCosts(unittest.TestCase):
    def day_with(self, quotes):
        inst = pd.DataFrame({"token": ["F", "S"] + [q[0] for q in quotes], "instrument_type": ["1", "0"] + ["2"] * len(quotes),
                             "option_type": ["0", "0"] + [q[1] for q in quotes], "strike": [np.nan, np.nan] + [q[2] for q in quotes],
                             "expiry": ["2026-09-15"] * (2 + len(quotes))})
        series = {}
        for tok, side, k, bid, ask, aq, age in quotes:
            series[tok] = nr.Series(np.array([int(-age * S)], dtype="int64"), np.array([ask]), np.array([bid]), np.array([ask]), np.array([50.0]), np.array([float(aq)]))
        series["F"] = fut_series()
        series["S"] = fut_series()
        return nr.TickDay("2026-09-10", inst, series)

    def test_eligibility_and_ranking(self):
        q = [("a", "1", 23400.0, 122.0, 123.0, 130, 0.5),    # eligible, |ask-125| = 2
             ("b", "1", 23450.0, 124.0, 125.0, 130, 0.5),    # eligible, |ask-125| = 0 -> wins
             ("c", "1", 23500.0, 98.0, 99.0, 130, 0.5),      # ask below band
             ("d", "1", 23350.0, 140.0, 151.0, 130, 0.5),    # ask above band
             ("e", "1", 23300.0, 120.0, 126.0, 130, 0.5),    # spread > 2%
             ("f", "1", 23550.0, 124.5, 125.0, 64, 0.5),     # less than one lot displayed
             ("g", "1", 23600.0, 124.5, 125.0, 130, 3.0)]    # stale (3 s)
        day = self.day_with(q)
        sel = nr.select_contract(day, "C", 0, 0, 23450.0)
        self.assertEqual(sel[1], "b")
        self.assertEqual(day.token("C", 23450.0), "b")

    def test_no_eligible_contract_is_unavailable_not_substituted(self):
        day = self.day_with([("c", "1", 23500.0, 98.0, 99.0, 130, 0.5)])
        self.assertEqual(nr.option_response(day, "C", 0, 0, 30, 23450.0)["status"], "unavailable")

    def test_unresolved_when_no_exit_quote(self):
        day = self.day_with([("b", "1", 23450.0, 124.0, 125.0, 130, 0.5)])
        self.assertEqual(nr.option_response(day, "C", 0, 0, 30, 23450.0)["status"], "unresolved")  # the only quote is >2 s old at t_x

    def test_cost_function_hand_check(self):
        buy, sell = 100.0 * 65, 110.0 * 65
        brk, exch, sebi = 40.0, 0.0003503 * (buy + sell), 1e-6 * (buy + sell)
        want = brk + 0.001 * sell + exch + sebi + 0.00003 * buy + 0.18 * (brk + exch + sebi)
        self.assertAlmostEqual(nr.cost_rupees(buy, sell), want, places=9)
        self.assertGreater(nr.cost_rupees(buy, sell, 1.5), nr.cost_rupees(buy, sell, 1.0))


class T3_PricingAndGuards(unittest.TestCase):
    def test_iv_roundtrip_and_expiry_floor(self):
        T = 5 / 365
        p = nr.bsm_price("C", 23450.0, 23450.0, T, 0.065, 0.14)
        self.assertAlmostEqual(nr.bsm_iv("C", p, 23450.0, 23450.0, T, 0.065), 0.14, places=5)
        t_us = int(dt.datetime(2026, 9, 15, 15, 29, tzinfo=nr.IST_TZ).timestamp() * 1e6)
        self.assertAlmostEqual(nr.years_to_expiry("2026-09-15", t_us), 120 / 86400 / 365)

    def test_put_call_parity(self):
        c = nr.bsm_price("C", 100, 100, 0.1, 0.05, 0.2)
        p = nr.bsm_price("P", 100, 100, 0.1, 0.05, 0.2)
        self.assertAlmostEqual(c - p, 100 - 100 * math.exp(-0.05 * 0.1), places=9)


class T4_TickRegistration(base.Base):
    def spec(self, **kw):
        s = {"hypothesis_id": "H-TS01-01", "title": "synthetic", "economic_mechanism": "m", "kind": "decay", "required_metrics": ["feat_a"],
             "feature_formula": "rmean(feat_a,{w})", "variants": [{"name": "w3", "w": 3}], "expected_sign": 1,
             "horizons": [{"delay": "earliest", "hold_s": 60}, {"delay_s": 2, "hold_s": 60}], "primary_statistic": "ic_r0",
             "baseline_and_controls": "placebos", "success_criteria": {"min_sessions_same_sign": 5, "ci_level": 0.95, "fdr_q": 0.1},
             "rejection_criteria": "r", "permitted_partition": "development"}
        s.update(kw)
        return s

    def test_register_and_budget_and_bad_horizons(self):
        nr.register_tick(self.spec(), self.ds)
        with self.assertRaises(nr.RegistrationError):
            nr.register_tick(self.spec(), self.ds)                                    # duplicate id
        for bad in ({"delay_s": 0, "hold_s": 5}, {"delay": "earliest", "delay_s": 1, "hold_s": 5}, {"delay_s": 1}, {"delay_s": 1, "hold_s": 5, "x": 1}):
            with self.assertRaises(nr.RegistrationError):
                nr.register_tick(self.spec(hypothesis_id="H-TS01-02", horizons=[bad]), self.ds)
        with self.assertRaises(nr.RegistrationError):
            nr.register_tick(self.spec(hypothesis_id="H-C01-01"), self.ds)              # tick ids are H-TS??-??
        with self.assertRaises(nr.RegistrationError):
            nr.register_tick(self.spec(hypothesis_id="H-TS01-03", permitted_partition="sealed"), self.ds)

    def test_tick_store_requires_manifest(self):
        with self.assertRaises(FileNotFoundError):
            nr.TickStore(self.ds)


if __name__ == "__main__":
    unittest.main()
