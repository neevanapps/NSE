using NiftySignal.MarketState;
using Xunit;

namespace NiftySignal.Tests.MarketState;

public class IntegrityTests
{
    private static readonly DateOnly Day = new(2026, 12, 1);
    private static readonly TimeSpan Ist = TimeSpan.FromMinutes(330);
    private static DateTimeOffset T(int h, int m, double s = 0) => new DateTimeOffset(Day.ToDateTime(new TimeOnly(h, m)), Ist).AddSeconds(s);
    private static BarFacts Bar(int seq, DateTimeOffset start, DateTimeOffset end, long tick = 0, bool verified = true, double? dur = null) =>
        new(seq, start, end, dur ?? (end - start).TotalSeconds, tick == 0 ? seq : tick, verified);

    private static ReceiptGapTracker Tracker(params DateTimeOffset[] receipts) { var t = new ReceiptGapTracker(Day); foreach (var r in receipts) t.Observe(r); return t; }

    [Fact]
    public void A_pause_of_exactly_five_seconds_is_not_a_gap_but_more_is()
    {
        Assert.Empty(Tracker(T(10, 0), T(10, 0, 5.0)).Gaps);
        Assert.Single(Tracker(T(10, 0), T(10, 0, 5.001)).Gaps);
    }

    [Fact]
    public void A_gap_outside_the_session_is_ignored_but_one_touching_it_counts()
    {
        Assert.Empty(Tracker(T(9, 0), T(9, 10)).Gaps);          // wholly before 09:15
        Assert.Single(Tracker(T(9, 14), T(9, 16)).Gaps);        // ends inside the session
        Assert.Empty(Tracker(T(15, 31), T(15, 40)).Gaps);       // wholly after 15:30
        Assert.Single(Tracker(T(15, 29), T(15, 40)).Gaps);      // starts inside the session
    }

    [Fact]
    public void Bars_overlapping_the_gap_with_closed_interval_are_non_clean()
    {
        var t = Tracker(T(10, 0), T(10, 0, 8));                                   // gap 10:00:00..10:00:08
        Assert.Contains(Reasons.GapOverlap, t.Classify(Bar(1, T(9, 59), T(10, 0))));        // touches the start
        Assert.Contains(Reasons.GapOverlap, t.Classify(Bar(2, T(10, 0, 8), T(10, 1))));     // touches the end
        Assert.Contains(Reasons.GapOverlap, t.Classify(Bar(3, T(10, 0, 2), T(10, 0, 4))));  // inside
        Assert.Empty(t.Classify(Bar(4, T(9, 58), T(9, 59, 59))));                           // before
    }

    [Fact]
    public void A_catch_up_bar_starting_within_one_second_after_the_gap_is_non_clean_inclusive()
    {
        var t = Tracker(T(10, 0), T(10, 0, 8));
        Assert.Contains(Reasons.CatchUp, t.Classify(Bar(1, T(10, 0, 8.5), T(10, 1))));
        Assert.Contains(Reasons.CatchUp, t.Classify(Bar(2, T(10, 0, 9), T(10, 1))));        // exactly 1 s
        Assert.Empty(t.Classify(Bar(3, T(10, 0, 9.001), T(10, 1))));
    }

    [Fact]
    public void Bars_closing_after_1530_are_unassessed_and_at_or_before_0930_presignal()
    {
        var t = Tracker(T(10, 0));
        Assert.Contains(Reasons.After1530, t.Classify(Bar(1, T(15, 29), T(15, 30, 1))));
        Assert.DoesNotContain(Reasons.After1530, t.Classify(Bar(2, T(15, 29), T(15, 30))));
        Assert.True(t.ClosesAtOrBefore0930(Bar(3, T(9, 20), T(9, 30))));
        Assert.False(t.ClosesAtOrBefore0930(Bar(4, T(9, 20), T(9, 30, 0.001))));
    }

    [Fact]
    public void Ongoing_silence_is_detected_before_the_next_tick_and_only_inside_the_session()
    {
        var t = Tracker(T(10, 0));
        Assert.False(t.SilentNow(T(10, 0, 5)));
        Assert.True(t.SilentNow(T(10, 0, 5.5)));
        Assert.False(Tracker(T(15, 29)).SilentNow(T(15, 31)));
        Assert.False(new ReceiptGapTracker(Day).SilentNow(T(10, 0)));                  // nothing received yet: not "silent" (warm-up handles it)
    }

    [Fact]
    public void Window_needs_n_complete_consecutive_bars_and_names_a_missing_bar()
    {
        var t = Tracker(T(10, 0));
        var bars = Enumerable.Range(1, 6).Where(i => i != 3).ToDictionary(i => i, i => Bar(i, T(10, i), T(10, i + 1)));
        var w = WindowChecks.Evaluate(bars, t, 6, 5);
        Assert.False(w.Clean); Assert.Contains(Reasons.MissingBar, w.Reasons);
        Assert.Equal(3, w.CleanRun);                                                    // bars 4,5,6
        Assert.Contains(Reasons.Incomplete, WindowChecks.Evaluate(bars, t, 2, 5).Reasons);
    }

    [Fact]
    public void Clean_window_has_no_reasons_and_unverified_zero_duration_and_multibar_each_block_it()
    {
        var t = Tracker(T(10, 0));
        Dictionary<int, BarFacts> Mk(Func<int, BarFacts> f) => Enumerable.Range(1, 5).ToDictionary(i => i, f);
        var ok = Mk(i => Bar(i, T(10, i), T(10, i + 1)));
        Assert.True(WindowChecks.Evaluate(ok, t, 5, 5).Clean);
        var unv = Mk(i => Bar(i, T(10, i), T(10, i + 1), verified: i != 2));
        Assert.Contains(Reasons.Unverified, WindowChecks.Evaluate(unv, t, 5, 5).Reasons);
        var zd = Mk(i => i == 4 ? Bar(i, T(10, i), T(10, i), dur: 0) : Bar(i, T(10, i), T(10, i + 1)));
        Assert.Contains(Reasons.ZeroDuration, WindowChecks.Evaluate(zd, t, 5, 5).Reasons);
        var ev = Mk(i => Bar(i, T(10, i), T(10, i + 1), tick: i >= 3 ? 99 : i)); // bars 3,4,5 share a source tick but have different close times: not one event
        Assert.Empty(WindowChecks.MultiBarEvents(ev.Values));
        var same = Mk(i => i >= 4 ? Bar(i, T(10, 3), T(10, 4), tick: 77) : Bar(i, T(10, i), T(10, i + 1)));
        var multi = WindowChecks.MultiBarEvents(same.Values);
        Assert.Equal(new HashSet<int> { 4, 5 }, multi);
        Assert.Contains(Reasons.MultiBarEvent, WindowChecks.Evaluate(same, t, 5, 5, multi).Reasons);
    }

    [Fact]
    public void A_gap_contaminates_every_window_containing_an_affected_bar_and_recovery_progress_counts_clean_bars()
    {
        var t = Tracker(T(10, 0), T(10, 0, 30));                                         // gap 10:00:00..10:00:30
        var bars = new Dictionary<int, BarFacts>
        {
            [1] = Bar(1, T(9, 58), T(9, 59)),
            [2] = Bar(2, T(9, 59), T(10, 0, 20)),     // overlaps the gap
            [3] = Bar(3, T(10, 0, 20), T(10, 0, 40)), // overlaps the gap
            [4] = Bar(4, T(10, 0, 40), T(10, 1)),     // clean
            [5] = Bar(5, T(10, 1), T(10, 2)),
            [6] = Bar(6, T(10, 2), T(10, 3)),
        };
        Assert.True(WindowChecks.Evaluate(bars, t, 6, 2).Clean);
        var w5 = WindowChecks.Evaluate(bars, t, 6, 5);
        Assert.False(w5.Clean); Assert.Contains(Reasons.GapOverlap, w5.Reasons);
        Assert.Equal(3, w5.CleanRun);
    }
}
