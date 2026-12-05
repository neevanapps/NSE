"""Tests for the pure guard logic of the owner-run extractor (no database)."""
import os, sys, unittest, datetime as dt

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "extract"))
import extract_dev_ticks as ex  # noqa: E402


class ExtractGuard(unittest.TestCase):
    def test_fifteen_approved_dates_no_intermediate_or_forward(self):
        self.assertEqual(len(ex.APPROVED_DATES), 15)
        for d in ("2026-10-05", "2026-10-07", "2026-10-08", "2026-10-09", "2026-10-02"):
            self.assertNotIn(d, ex.APPROVED_DATES)

    def test_non_approved_date_refused(self):
        with self.assertRaises(SystemExit):
            ex.check_dates(["2026-09-10", "2026-10-05"])
        self.assertEqual(ex.check_dates(["2026-09-11", "2026-09-10"]), ["2026-09-10", "2026-09-11"])

    def test_window_is_inside_the_requested_day_ist(self):
        lo, hi = ex.session_window_utc("2026-09-10")
        self.assertEqual(lo.isoformat(), "2026-09-10T03:44:00+00:00")
        self.assertEqual(hi.isoformat(), "2026-09-10T10:01:00+00:00")

    def test_microsecond_conversion_exact(self):
        t = dt.datetime(2026, 9, 10, 4, 0, 0, 123456, tzinfo=dt.timezone.utc)
        self.assertEqual(ex.us(t), 1789012800123456)
        self.assertEqual(ex.us(t.astimezone(dt.timezone(dt.timedelta(hours=5, minutes=30)))), ex.us(t))


if __name__ == "__main__":
    unittest.main()
