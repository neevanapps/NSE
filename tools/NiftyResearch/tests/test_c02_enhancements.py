"""Tests for the cycle-C02 evaluator enhancements (SYNTHETIC fixtures only): delayed labels, hit rate, excursions,
decay/delay sweeps, redundancy, cumulative ledgers. Run: python -m unittest discover -s tools/NiftyResearch/tests -v"""
import contextlib, io, os, shutil, sys, unittest
import numpy as np
import pandas as pd

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import nifty_research as nr  # noqa: E402
import test_nifty_research as base  # noqa: E402


def add_high_low(home):
    for d in base.DEV_DATES:
        p = os.path.join(home, "dev/bars_wide", f"nifty_{d}_bars_wide.csv")
        df = pd.read_csv(p)
        df["fut_high"] = df[["fut_open", "fut_close"]].max(axis=1) + 0.5
        df["fut_low"] = df[["fut_open", "fut_close"]].min(axis=1) - 0.5
        df.to_csv(p, index=False)


class C02Base(base.Base):
    def setUp(self):
        super().setUp()
        add_high_low(self.h)
        self.ds = nr.DevDataset()


def ramp_df(n=100):
    op = 100.0 + np.arange(n)
    return pd.DataFrame({"fut_open": op, "fut_close": op + 1, "fut_high": op + 1.5, "fut_low": op - 0.5,
                         "end_ts": 1000.0 + 180.0 * np.arange(n)})


class E01_DelayedLabels(C02Base):
    def test_nominal_label_paths_equal_forward_labels(self):
        df = self.ds.load(base.DEV_DATES[0])
        for kw in ({"bars": 3}, {"seconds": 600}):
            y0, e0 = nr.forward_labels(df, kw.get("bars"), kw.get("seconds"))
            lp = nr.label_paths(df, **kw)
            self.assertTrue(np.allclose(y0, lp["y"], equal_nan=True))
            self.assertTrue(np.allclose(e0, lp["elapsed"], equal_nan=True))

    def test_delay_uses_first_observed_close_not_interpolation(self):
        df = ramp_df()
        t = df["end_ts"].to_numpy()
        for dly, r_off in ((1, 1), (179, 1), (180, 1), (181, 2), (500, 3)):
            lp = nr.label_paths(df, bars=3, delay_s=dly)
            i = 10
            r = i + r_off
            self.assertAlmostEqual(lp["delay"][i], t[r] - t[i])
            self.assertGreaterEqual(lp["delay"][i], dly)
            self.assertEqual(lp["entry"][i], df["fut_close"].iloc[r])   # an actual observed print
            self.assertEqual(lp["y"][i], df["fut_close"].iloc[r + 3] - df["fut_close"].iloc[r])

    def test_delay_bars(self):
        lp = nr.label_paths(ramp_df(), bars=3, delay_bars=2)
        self.assertEqual(lp["entry"][10], 100.0 + 12 + 1)
        self.assertEqual(int(lp["first"][10]), 13)

    def test_label_never_uses_bars_before_entry(self):
        df = ramp_df()
        lp = nr.label_paths(df, bars=3, delay_s=1)
        self.assertTrue((lp["first"][np.isfinite(lp["y"])] > np.where(np.isfinite(lp["y"]))[0]).all())

    def test_registration_validates_delay_keys(self):
        for bad in ({"bars": 3, "delay_s": 0}, {"bars": 3, "delay_s": 1, "delay_bars": 1}, {"bars": 3, "delay_bars": 1.5}, {"bars": 3, "foo": 1}):
            with self.assertRaises(nr.RegistrationError):
                nr.register(base.spec(horizons=[bad]), self.ds)
        nr.register(base.spec(horizons=[{"bars": 3, "delay_s": 1}, {"bars": 3, "delay_bars": 1}]), self.ds)

    def test_evaluation_with_delays_is_deterministic_and_reports_achieved_delay(self):
        nr.register(base.spec(horizons=[{"bars": 3, "delay_s": 1}, {"bars": 3, "delay_s": 200}]), self.ds)
        out = nr.evaluate("H-C01-01", self.ds)
        self.assertEqual(len(out["tests"]), 2)
        self.assertTrue(nr.evaluate("H-C01-01", self.ds, reproduce=True)["reproduced"])
        res = nr._jload(nr.led("results/" + [f for f in os.listdir(nr.led("results"))][0]))
        self.assertAlmostEqual(res["primary_tests"][0]["achieved_delay_seconds"]["median"], 180.0)
        self.assertAlmostEqual(res["primary_tests"][1]["achieved_delay_seconds"]["median"], 360.0)


class E02_DirectionalStats(C02Base):
    def test_hit_rate_and_excursions_hand_checked(self):
        df = ramp_df()
        lp = nr.label_paths(df, bars=3)
        res = nr._directional_stats(df, np.ones(len(df)), lp, np.ones(len(df), bool), 1)
        self.assertEqual(res["hit_rate"], 1.0)
        self.assertAlmostEqual(res["mfe_mean"], 3.5)
        self.assertAlmostEqual(res["mae_mean"], 0.5)
        self.assertAlmostEqual(res["mean_directed_move"], 3.0)
        short = nr._directional_stats(df, -np.ones(len(df)), lp, np.ones(len(df), bool), 1)
        self.assertEqual(short["hit_rate"], 0.0)
        self.assertAlmostEqual(short["mfe_mean"], 0.5)     # excursions swap for the opposite direction
        self.assertAlmostEqual(short["mae_mean"], 3.5)

    def test_expected_sign_flips_direction(self):
        df = ramp_df()
        lp = nr.label_paths(df, bars=3)
        res = nr._directional_stats(df, np.ones(len(df)), lp, np.ones(len(df), bool), -1)
        self.assertEqual(res["hit_rate"], 0.0)

    def test_too_few_active_bars_is_unavailable(self):
        df = ramp_df(20)
        self.assertIsNone(nr._directional_stats(df, np.ones(20), nr.label_paths(df, bars=3), np.ones(20, bool), 1))


class E03_DiagnoseAndRedundancy(C02Base):
    planted = True

    def test_diagnose_requires_registration_and_evaluation(self):
        with self.assertRaises(nr.RegistrationError):
            nr.diagnose("H-C01-01", self.ds)
        nr.register(base.spec(), self.ds)
        with self.assertRaises(nr.RegistrationError):
            nr.diagnose("H-C01-01", self.ds)

    def test_planted_signal_shows_positive_hit_excess_and_decay(self):
        nr.register(base.spec(variants=[{"name": "w1", "w": 2}]), self.ds)
        nr.evaluate("H-C01-01", self.ds)
        out = nr.diagnose("H-C01-01", self.ds)
        v = out["variants"]["w1"]
        agg = v["per_horizon"]["b3"]["aggregate_over_sessions"]
        self.assertGreater(agg["hit_excess"]["mean_adj"], 0)
        self.assertIn("b1", v["decay_vs_horizon"])
        self.assertIn("db1", "".join(v["decay_vs_delay"]))
        self.assertTrue(os.path.isfile(nr.led("results/diag_H-C01-01.json")))

    def test_redundancy_matrix(self):
        r = nr.redundancy(["expr:feat_a", "expr:feat_a*3", "expr:feat_b"], self.ds)
        p = r["pearson_mean_over_sessions"]
        self.assertAlmostEqual(p["expr:feat_a"]["expr:feat_a*3"], 1.0, places=6)
        self.assertLess(abs(p["expr:feat_a"]["expr:feat_b"]), 0.3)
        self.assertEqual(p["expr:feat_a"]["expr:feat_a"], 1.0)

    def test_redundancy_rejects_unregistered_and_noncausal_syntax(self):
        with self.assertRaises(nr.RegistrationError):
            nr.redundancy(["H-X-1:v"], self.ds)
        with self.assertRaises(nr.RegistrationError):
            nr.redundancy(["expr:lag(feat_a,-1)"], self.ds)


class E04_CumulativeLedger(C02Base):
    def test_prior_ledger_counts_in_bh_and_cycle_isolated(self):
        nr.register(base.spec(), self.ds)
        nr.evaluate("H-C01-01", self.ds)
        os.environ["NIFTY_RESEARCH_LEDGER"] = "ledger_c02"
        try:
            nr.init_cycle("C02", {"max_hypotheses": 3, "max_total_tests": 10}, prior=["ledger"])
            self.assertEqual(nr.cycle()["prior_ledgers"], ["ledger"])
            self.assertEqual(len(nr.prior_evaluations()), 2)
            nr.register(base.spec(hid="H-C02-01"), self.ds)
            nr.evaluate("H-C02-01", self.ds)
            rep = nr.render_report()
            self.assertIn("2 from prior cycles", rep)
            with self.assertRaises(nr.RegistrationError):
                nr.init_cycle("C02b", prior=["ledger_missing"]) if False else nr.init_cycle("C02", prior=["ledger"])
        finally:
            os.environ.pop("NIFTY_RESEARCH_LEDGER", None)

    def test_bad_ledger_name_refused(self):
        os.environ["NIFTY_RESEARCH_LEDGER"] = "../dev"
        try:
            with self.assertRaises(nr.RegistrationError):
                nr.led("x")
        finally:
            os.environ.pop("NIFTY_RESEARCH_LEDGER", None)

    def test_sealed_partition_still_refused(self):
        with self.assertRaises(nr.PartitionError):
            self.ds.load(base.SEALED_DATE)


if __name__ == "__main__":
    unittest.main()
