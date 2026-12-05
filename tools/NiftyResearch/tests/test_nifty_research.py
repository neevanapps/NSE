"""Validation tests for NiftyResearch using SYNTHETIC fixtures only (no market data, no database).
Run:  python -m unittest discover -s tools/NiftyResearch/tests -v
"""
import contextlib, io, json, os, shutil, sys, tempfile, unittest
import numpy as np
import pandas as pd

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
import nifty_research as nr  # noqa: E402

DEV_DATES = ["2026-09-10", "2026-09-11", "2026-09-15", "2026-09-16", "2026-09-17", "2026-09-18"]
SEALED_DATE = "2026-10-05"
N = 120


def make_session(seed, planted, split=True, nan_range=None):
    rng = np.random.default_rng(seed)
    z = rng.standard_normal(N)
    op = np.zeros(N)
    cl = np.zeros(N)
    prev = 22000.0
    for i in range(N):
        op[i] = prev
        drift = 0.5 * z[i - 1] if (planted and i > 0) else 0.0
        cl[i] = op[i] + drift + rng.normal(0, 1)
        prev = cl[i]
    ends = [(9 * 60 + 18 + 3 * i) for i in range(N)]
    end_ist = [f"2026-09-10T{m // 60:02d}:{m % 60:02d}:00+05:30" for m in ends]
    end_utc = [f"2026-09-10T{(m - 330) // 60:02d}:{(m - 330) % 60:02d}:00Z" for m in ends]
    f = z.copy()
    if nan_range:
        f[nan_range[0]:nan_range[1]] = np.nan
    bars = pd.DataFrame({"bar_seq": np.arange(N), "end_ist": end_ist, "end_utc": end_utc, "flag_bar_valid": True,
                         "fut_open": op, "fut_close": cl, "feat_a": f, "feat_b": rng.standard_normal(N)})
    ev = pd.DataFrame({"seq": np.arange(N), "event_id": np.arange(N), "sibling_ordinal": 0, "sibling_count": 1, "zero_duration": 0,
                       "bar_source_tick_count": 5, "bar_max_tick_share": 0.3, "w10_dominated": 0})
    if split:
        ev.loc[40:42, "event_id"] = 40
        ev.loc[40:42, "sibling_ordinal"] = [0, 1, 2]
        ev.loc[40:42, "sibling_count"] = 3
        ev.loc[41:42, "zero_duration"] = 1
        ev.loc[38:44, "w10_dominated"] = 1
    return bars, ev


def make_home(planted=False, nan_session=None):
    h = tempfile.mkdtemp(prefix="nr_fixture_")
    for sub in ("dev/bars_wide", "dev/bar_event_meta", "sealed/bars_wide", "ledger"):
        os.makedirs(os.path.join(h, sub))
    dates = []
    for i, d in enumerate(DEV_DATES):
        bars, ev = make_session(100 + i, planted, nan_range=(20, 60) if d == nan_session else None)
        bars.to_csv(os.path.join(h, "dev/bars_wide", f"nifty_{d}_bars_wide.csv"), index=False)
        ev.to_csv(os.path.join(h, "dev/bar_event_meta", f"bar_event_meta_{d}.csv"), index=False)
        dates.append({"date": d, "instruments": {"futures": {"symbol": "FUT"}, "weekly_option_expiry": "2026-09-15"},
                      "governance": {"adr004_exposure_class": "consumed"}})
    bars, _ = make_session(999, False)
    bars.to_csv(os.path.join(h, "sealed/bars_wide", f"nifty_{SEALED_DATE}_bars_wide.csv"), index=False)
    nr._jdump({"dataset_version": "fixture_v1", "governance": {"adr": "fixture"}, "partitions": {"development": DEV_DATES}, "dates": dates}, os.path.join(h, "dev/manifest_dev.json"))
    with open(os.path.join(h, "dev/metric_dictionary.csv"), "w") as fh:
        fh.write("column,family\nfeat_a,test\nfeat_b,test\n")
    nr._jdump({"metrics": []}, os.path.join(h, "dev/metric_registry_fixed13650-summary-v1.json"))
    return h


def spec(hid="H-C01-01", **kw):
    s = {"hypothesis_id": hid, "title": "synthetic", "economic_mechanism": "synthetic persistence", "required_metrics": ["feat_a"],
         "feature_formula": "rmean(feat_a,{w})", "variants": [{"name": "w3", "w": 3}], "expected_sign": 1,
         "horizons": [{"bars": 3}, {"seconds": 600}], "primary_statistic": "ic_r0",
         "baseline_and_controls": "shift placebo, cross-session placebo, time-of-day matched", "success_criteria": {"min_sessions_same_sign": 5, "ci_level": 0.95, "fdr_q": 0.10},
         "rejection_criteria": "CI includes 0 or fails placebo", "permitted_partition": "development"}
    s.update(kw)
    return s


class Base(unittest.TestCase):
    planted = False
    nan_session = None

    def setUp(self):
        self.h = make_home(self.planted, self.nan_session)
        os.environ["NIFTY_RESEARCH_HOME"] = self.h
        self.ds = nr.DevDataset()
        nr.init_cycle("C-TEST")

    def tearDown(self):
        os.environ.pop("NIFTY_RESEARCH_HOME", None)
        shutil.rmtree(self.h, ignore_errors=True)


class T01_ProductionBarCompatibility(Base):
    def test_columns_order_and_event_join(self):
        df = self.ds.load(DEV_DATES[0])
        self.assertEqual(len(df), N)
        self.assertTrue((df["bar_seq"].diff().dropna() == 1).all())
        for c in ("end_ts", "tod_min", "dte_cal", "event_id", "sibling_ordinal", "sibling_count", "ev_zero_duration", "w10_dominated"):
            self.assertIn(c, df.columns)
        self.assertEqual(int(df["dte_cal"].iloc[0]), 5)

    def test_load_returns_copy(self):
        a = self.ds.load(DEV_DATES[0])
        a["feat_a"] = 0.0
        self.assertNotEqual(float(self.ds.load(DEV_DATES[0])["feat_a"].abs().sum()), 0.0)


class T02_DeterministicHashes(Base):
    planted = True

    def test_two_independent_homes_give_identical_output(self):
        nr.register(spec(), self.ds)
        a = nr.evaluate("H-C01-01", self.ds)
        h2 = make_home(True)
        os.environ["NIFTY_RESEARCH_HOME"] = h2
        try:
            ds2 = nr.DevDataset()
            nr.init_cycle("C-TEST")
            r2 = nr.register(spec(), ds2)
            b = nr.evaluate("H-C01-01", ds2)
            self.assertEqual(r2["reg_hash"][:8], nr._jload(os.path.join(self.h, "ledger/results", os.listdir(os.path.join(self.h, "ledger/results"))[0]))["reg_hash"][:8])
            self.assertEqual(a["output_hash"], b["output_hash"])
        finally:
            shutil.rmtree(h2, ignore_errors=True)


class T03_UnauthorizedPartitionRejected(Base):
    def test_rejects_sealed_malformed_and_traversal(self):
        for bad in (SEALED_DATE, "2026-11-04", "2026-10-02", "../sealed/x", "2026-09-10/../..", None, ""):
            with self.assertRaises(nr.PartitionError):
                self.ds.load(bad)
        with self.assertRaises(nr.PartitionError):
            self.ds._path("..", "sealed")
        with open(os.path.join(self.h, "ledger/access_audit.log")) as fh:
            log = fh.read()
        self.assertIn("REJECT non-development date", log)

    def test_sealed_file_exists_but_is_not_served(self):
        self.assertTrue(os.path.isfile(os.path.join(self.h, "sealed/bars_wide", f"nifty_{SEALED_DATE}_bars_wide.csv")))
        with self.assertRaises(nr.PartitionError):
            self.ds.load(SEALED_DATE)

    def test_hypothesis_cannot_request_other_partition(self):
        with self.assertRaises(nr.RegistrationError):
            nr.register(spec(permitted_partition="intermediate"), self.ds)

    def test_cli_exit_code(self):
        buf = io.StringIO()
        with contextlib.redirect_stderr(buf):
            self.assertEqual(nr.main(["evaluate", "H-C01-99"]), 2)
        self.assertIn("REFUSED", buf.getvalue())


class T04_RegistrationEnforcement(Base):
    def test_unregistered_evaluation_refused(self):
        with self.assertRaises(nr.RegistrationError):
            nr.evaluate("H-C01-01", self.ds)

    def test_missing_field_unknown_column_bad_sign(self):
        s = spec()
        del s["rejection_criteria"]
        with self.assertRaises(nr.RegistrationError):
            nr.register(s, self.ds)
        with self.assertRaises(nr.RegistrationError):
            nr.register(spec(required_metrics=["feat_a", "no_such_col"]), self.ds)
        with self.assertRaises(nr.RegistrationError):
            nr.register(spec(feature_formula="rmean(feat_b,{w})"), self.ds)  # undeclared column
        with self.assertRaises(nr.RegistrationError):
            nr.register(spec(expected_sign=0), self.ds)
        s = spec()
        s["success_criteria"] = {"ci_level": 0.95}
        with self.assertRaises(nr.RegistrationError):
            nr.register(s, self.ds)

    def test_forward_looking_and_unsafe_formulas_rejected(self):
        for f in ("lag(feat_a,-1)", "__import__('os').system('x')", "feat_a.shift(-1)", "rmean(feat_a,1000)", "feat_a ** 2", "open('x')"):
            with self.assertRaises(nr.RegistrationError, msg=f):
                nr.register(spec(feature_formula=f), self.ds)

    def test_duplicate_budget_and_double_evaluation(self):
        nr.register(spec(), self.ds)
        with self.assertRaises(nr.RegistrationError):
            nr.register(spec(), self.ds)
        p = os.path.join(self.h, "ledger/cycle.json")
        c = nr._jload(p)
        c["budget"]["max_total_tests"] = 3
        nr._jdump(c, p)
        with self.assertRaises(nr.RegistrationError):
            nr.register(spec("H-C01-02"), self.ds)  # 2 + 2 tests > 3
        nr.evaluate("H-C01-01", self.ds)
        with self.assertRaises(nr.RegistrationError):
            nr.evaluate("H-C01-01", self.ds)

    def test_tampered_registration_detected(self):
        nr.register(spec(), self.ds)
        p = os.path.join(self.h, "ledger/hypotheses.jsonl")
        r = nr._read_jsonl(p)[0]
        r["spec"]["expected_sign"] = -1
        with open(p, "w") as fh:
            fh.write(json.dumps(r) + "\n")
        with self.assertRaises(nr.RegistrationError):
            nr.evaluate("H-C01-01", self.ds)

    def test_every_attempt_preserved_including_failures(self):
        nr.register(spec(), self.ds)
        nr.evaluate("H-C01-01", self.ds)
        self.assertEqual(len(nr._read_jsonl(nr.led("hypotheses.jsonl"))), 1)
        self.assertEqual(nr._read_jsonl(nr.led("evaluations.jsonl"))[0]["status"], "COMPLETED")
        self.assertIn("NO EDGE ESTABLISHED", nr.render_report())


class T05_CausalFeatureAvailability(Base):
    def test_whitelisted_features_pass_truncation_test(self):
        df = self.ds.load(DEV_DATES[0])
        cols = set(df.columns)
        for f in ("rmean(feat_a,5)", "ez(feat_a,20)", "diff(feat_a,2)", "ewm(feat_a,8)", "cumsum(feat_a)", "ratio(feat_a,feat_b)"):
            tree, _ = nr.parse_formula(f, cols)
            self.assertTrue(nr.causality_check(tree, df, 7))

    def test_truncation_test_catches_lookahead(self):
        df = self.ds.load(DEV_DATES[0])
        tree, _ = nr.parse_formula("lag(feat_a,1)", set(df.columns))
        original = nr.FUNCS["lag"]
        nr.FUNCS["lag"] = lambda x, k: x.shift(-int(k))  # simulated forward-looking implementation
        try:
            with self.assertRaises(nr.CausalityError):
                nr.causality_check(tree, df, 7)
        finally:
            nr.FUNCS["lag"] = original


class T06_ForwardLabelIsolation(Base):
    def test_label_ignores_bars_beyond_horizon_and_feature_ignores_prices(self):
        df = self.ds.load(DEV_DATES[0])
        y, _ = nr.forward_labels(df, bars=3)
        df2 = df.copy()
        df2.loc[60:, "fut_close"] += 500.0
        y2, _ = nr.forward_labels(df2, bars=3)
        self.assertTrue(np.array_equal(y[:56], y2[:56], equal_nan=True))  # bars whose horizon ends before bar 60
        self.assertTrue(np.isnan(y[-3:]).all())  # end-of-session labels are unavailable, never truncated
        tree, _ = nr.parse_formula("rmean(feat_a,3)", set(df.columns))
        f1, f2 = nr.eval_formula(tree, df), nr.eval_formula(tree, df2)
        self.assertTrue(np.array_equal(f1.to_numpy(), f2.to_numpy(), equal_nan=True))  # features are blind to labels/prices

    def test_time_horizon_label_end_never_exceeds_horizon(self):
        df = self.ds.load(DEV_DATES[0])
        y, el = nr.forward_labels(df, seconds=600)
        self.assertTrue(np.nanmax(el) <= 600)
        self.assertTrue(np.nanmin(el[np.isfinite(el)]) >= 180)


class T07_SplitEventHandling(Base):
    def test_masks_do_not_treat_siblings_as_independent(self):
        df = self.ds.load(DEV_DATES[0])
        base = nr.base_mask(df)
        m = nr.sens_masks(df, base)
        self.assertEqual(int(m["collapsed_to_events"][40:43].sum()), 1)  # three siblings -> one event
        self.assertEqual(int(m["all_bars"][40:43].sum()), 3)
        self.assertEqual(int(m["excl_event_dominated"][38:45].sum()), 0)

    def test_independent_events_reported_below_pooled_bars(self):
        nr.register(spec(), self.ds)
        nr.evaluate("H-C01-01", self.ds)
        res = nr._jload(os.path.join(self.h, "ledger/results", os.listdir(os.path.join(self.h, "ledger/results"))[0]))
        t = res["primary_tests"][0]
        self.assertLess(t["independent_source_events"], t["pooled_bars_not_independent"])
        self.assertIn("excl_event_dominated", t["sensitivity"])
        self.assertIn("collapsed_to_events", t["sensitivity"])


class T08_MissingFeatureBehavior(Base):
    nan_session = DEV_DATES[2]

    def test_missing_is_nan_not_zero_and_is_reported(self):
        df = self.ds.load(DEV_DATES[2])
        tree, _ = nr.parse_formula("ratio(feat_a,feat_b)", set(df.columns))
        df.loc[5, "feat_b"] = 0.0
        self.assertTrue(np.isnan(nr.eval_formula(tree, df).iloc[5]))  # divide by zero is unavailable
        nr.register(spec(), self.ds)
        nr.evaluate("H-C01-01", self.ds)
        res = nr._jload(os.path.join(self.h, "ledger/results", os.listdir(os.path.join(self.h, "ledger/results"))[0]))
        miss = res["primary_tests"][0]["feature_missingness_by_session"]
        self.assertGreater(miss[DEV_DATES[2]], 0.2)
        self.assertEqual(miss[DEV_DATES[0]], 0.0)

    def test_too_few_observations_gives_nan_statistic(self):
        f = np.full(200, np.nan)
        y = np.random.default_rng(1).standard_normal(200)
        s, k = nr.session_stat("ic_r0", f, y, np.ones(200, bool))
        self.assertTrue(np.isnan(s))
        self.assertEqual(k, 0)


class T09_SessionLevelReporting(Base):
    def test_null_data_is_rejected_and_uncertainty_is_reported(self):
        nr.register(spec(), self.ds)
        nr.evaluate("H-C01-01", self.ds)
        res = nr._jload(os.path.join(self.h, "ledger/results", os.listdir(os.path.join(self.h, "ledger/results"))[0]))
        for t in res["primary_tests"]:
            self.assertEqual(t["summary"]["n_sessions"], 6)
            self.assertEqual(len(t["per_session_stat"]), 6)
            self.assertEqual(len(t["summary"]["ci"]), 2)
            self.assertGreaterEqual(t["p"], 1 / 32 - 1e-9)  # exact sign-flip floor for n=6
            self.assertEqual(t["verdict"], "REJECTED")  # nothing planted
            for k in ("placebo_shift", "placebo_cross_session", "tod_matched"):
                self.assertIn(k, t["negative_controls_and_baselines"])
            self.assertTrue(any(k.startswith("dte_") for k in t["dte_conditioned"]))
        self.assertTrue(any("NOT independent" in n for n in res["notes"]))

    def test_small_n_floor_of_signflip_p(self):
        self.assertAlmostEqual(nr.signflip_p([1, 1, 1, 1], 0), 2 / 16)  # four sessions can never reach 0.05

    def test_bh_adjustment(self):
        a = nr.bh_adjust([0.01, 0.04, 0.03, 0.5])
        self.assertAlmostEqual(a[0], 0.04)
        self.assertTrue(all(0 <= x <= 1 for x in a))


class T10_Reproducibility(Base):
    planted = True

    def test_registered_experiment_reproduces(self):
        nr.register(spec(), self.ds)
        a = nr.evaluate("H-C01-01", self.ds)
        b = nr.evaluate("H-C01-01", self.ds, reproduce=True)
        self.assertTrue(b["reproduced"])
        self.assertEqual(b["output_hash"], a["output_hash"])
        self.assertEqual(len(nr._read_jsonl(nr.led("evaluations.jsonl"))), 1)  # reproduction consumes no budget

    def test_planted_signal_is_detectable(self):
        nr.register(spec(horizons=[{"bars": 1}]), self.ds)
        out = nr.evaluate("H-C01-01", self.ds)
        t = out["tests"][0]
        self.assertGreater(t["mean_adj"], 0)
        self.assertLessEqual(t["p"], 0.07)


if __name__ == "__main__":
    unittest.main()
