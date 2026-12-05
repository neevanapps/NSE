"""Research eligibility rules, version 2 (RESEARCH ONLY).

This is NOT the production Execution integrity policy and injects nothing into production code or the Level-5 sidecar.
It reads receipt timestamps of the FROZEN raw futures ticks and applies the rules fixed before any outcome analysis
(docs/research/l5-audit-2026-12-01/forward-prep/04-datasets-and-eligibility.md, rules 1-4):
  1. gap      = pause between consecutive futures ReceivedAt values strictly greater than 5 s, inside 09:15-15:30 IST
  2. a bar is non-clean if it overlaps the gap (closed interval) or STARTS within 1 s (inclusive) after the gap ended (catch-up bar)
  3. bars closing after 15:30 IST are unassessed
  4. a window is clean only if no bar in it is non-clean; bars are never renumbered, dropped, bridged or compressed.
Why it exists: the replay never supplies the production `FeedGap` event kind (it is "supplied by a caller that knows"), so the dataset's own
`feed_gap_events` / `window_feed_gap_bars` are 0 on real data. The dataset files are left untouched; this module produces a separately versioned mask.
"""
from __future__ import annotations
RULE_VERSION = 'research-eligibility-rules-v2'
MASK_SCHEMA = 'nifty-research-eligibility-mask/2'
GAP_S = 5.0
CATCHUP_S = 1.0
IST_OFFSET_S = 19800
LO_UTC_S = 9 * 3600 + 15 * 60 - IST_OFFSET_S      # 09:15 IST as seconds of the UTC day
CLOSE_UTC_S = 15 * 3600 + 30 * 60 - IST_OFFSET_S  # 15:30 IST
# Recorded disconnection / gap evidence (forward-prep/01-integrity-report.md). Applied in addition to the rule; retrospective by nature.
RECORDED = {
    '2026-11-30': {'short_gap': (179, 191, 194, 200, 216, 250), 'catchup': (201,), 'outage': ()},
    '2026-12-01': {'short_gap': (197, 203, 222, 236, 240, 242), 'catchup': (223,), 'outage': (206, 208, 209)},
}
CAUSAL_REASONS = ('gap_overlap', 'catch_up', 'after_1530')   # observable at bar close from receipt times and the clock
RETRO_REASON = 'recorded_audit'                                # known only from the post-hoc audit

METRICS = {  # id -> (rolling column prefix, family, scope, production display name)
    'f_price': ('fut_price_dir', 'price', 'futures'), 'f_strict': ('fut_strict_dir', 'flow', 'futures'), 'f_enriched': ('fut_enriched_dir', 'flow', 'futures'),
    'f_ofi_l1': ('fut_ofi_l1', 'book', 'futures'), 'f_md_l1': ('fut_microdev_l1', 'book', 'futures'), 'f_ofi5': ('fut_ofi5', 'book', 'futures'),
    'f_md5': ('fut_microdev5', 'book', 'futures'), 'f_depth': ('fut_depth_l5', 'book', 'futures'),
    'o_strict': ('opt_strict_dir', 'flow', 'options'), 'o_enriched': ('opt_enriched_dir', 'flow', 'options'), 'o_activity': ('opt_activity_dir', 'flow', 'options'),
    'o_ofi_l1': ('opt_ofi_l1_dir', 'book', 'options'), 'o_md_l1': ('opt_microdev_l1_dir', 'book', 'options'), 'o_greek': ('opt_greek_delta_dir', 'price', 'options'),
    'o_ofi5': ('opt_ofi5_dir', 'book', 'options'), 'o_md5': ('opt_microdev5_dir', 'book', 'options'), 'o_depth': ('opt_depth_l5_dir', 'book', 'options'),
}
PRIMARY = ('f_price', 'f_enriched', 'f_ofi5', 'f_md5', 'o_greek', 'o_activity', 'o_ofi5', 'o_md5')
FAMILIES = {'price_confirmation': ('f_price', 'o_greek'), 'traded_flow': ('f_enriched', 'o_activity'), 'order_book': ('f_ofi5', 'f_md5', 'o_ofi5', 'o_md5')}
# Production Dashboard display convention (docs/TOP5_MICROSTRUCTURE_DESIGN.md: "IV, Vega, MicroDev directions stay inverted"): displayed MicroDev = -raw. The study uses the DISPLAY convention so that
# a positive score reads the same way as the production grid; raw = -display for exactly these four metrics. Greek Delta Dir is NOT inverted (since 2026-11-24).
DISPLAY_INVERTED = ('f_md_l1', 'f_md5', 'o_md_l1', 'o_md5')
RAW_ONLY = ('f_md_l1', 'f_md5', 'o_md_l1', 'o_md5', 'o_greek', 'f_depth', 'o_depth')  # score input = raw value; every other metric uses ratio = num/den x 100 (see dictionary)


def receipt_gaps(receipts, threshold=GAP_S, lo=LO_UTC_S, hi=CLOSE_UTC_S):
    """Gaps (start, end) between consecutive receipt times (seconds of the UTC day, in id order) strictly longer than `threshold`, touching [lo, hi]."""
    out, prev = [], None
    for r in receipts:
        if prev is not None and r - prev > threshold and r >= lo and prev <= hi:
            out.append((prev, r))
        prev = r
    return out


def classify_bars(bars, gaps, recorded=None, close_s=CLOSE_UTC_S, catchup_s=CATCHUP_S):
    """bars: iterable of (seq, start_s, end_s). Returns {seq: set(reasons)} only for non-clean bars."""
    reasons = {}
    for seq, bs, be in bars:
        r = set()
        for gs, ge in gaps:
            if bs <= ge and be >= gs: r.add('gap_overlap')
            elif ge <= bs <= ge + catchup_s: r.add('catch_up')
        if be > close_s: r.add('after_1530')
        if r: reasons[seq] = r
    if recorded:
        for kind, seqs in recorded.items():
            for s in seqs: reasons.setdefault(s, set()).add(RETRO_REASON)
    return reasons


def window_contamination(reasons, seqs):
    """Counts inside a window: bars with a causal reason, bars flagged ONLY by the recorded audit (retrospective), and the reason names."""
    causal = retro_only = 0
    names = set()
    for s in seqs:
        r = reasons.get(s)
        if not r: continue
        names |= r
        if r & set(CAUSAL_REASONS): causal += 1
        else: retro_only += 1
    return causal, retro_only, sorted(names)


def all_bars_ok(cum_bad, lo, hi):
    """cum_bad[b] = count of unsupported bars up to and including bar b (index 0 unused); True if the window lo..hi has none."""
    return cum_bad[hi] - cum_bad[lo - 1] == 0
