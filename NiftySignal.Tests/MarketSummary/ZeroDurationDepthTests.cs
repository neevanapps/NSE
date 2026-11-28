using NiftySignal.MarketSummary;

namespace NiftySignal.Tests.MarketSummary;

/// <summary>
/// Verified zero-duration bars (follow-on bars closed by one futures trade) do not invalidate an accumulated Depth L5 / MicroDev5 window when their attested row is genuinely empty.
/// The recorded case of 2026-11-23: bars 184 and 185 both ended 05:45:26.6089890Z and every basket contract logged "no depth message in the bar" for bar 185.
/// </summary>
public class ZeroDurationDepthTests
{
    static readonly Basket TheBasket = BasketResolver.Resolve(new DateOnly(2026, 11, 26), 26_000,
        Enumerable.Range(0, 11).Select(i => 25_750d + i * 50).Select(x => new ListedStrike(x, $"CE{x:0}", $"PE{x:0}")).ToList());

    static readonly DateTimeOffset T0 = new(2026, 11, 23, 4, 0, 0, TimeSpan.Zero);

    /// <summary>Ten-second bars closed by tick 1000 + n; each listed bar is instead a follow-on of the bar before it (same instant, same tick).</summary>
    static List<BarFormation> Bars(int count, params int[] followOns)
    {
        var list = new List<BarFormation>();
        var end = T0;
        long tick = 1000;
        for (var b = 1; b <= count; b++)
        {
            if (followOns.Contains(b)) { list.Add(new(b, end, end, 0d, tick, tick)); continue; }
            var start = end;
            end = start.AddSeconds(10);
            tick++;
            list.Add(new(b, start, end, 10d, tick, tick));
        }

        return list;
    }

    static DepthBar Good(int bar, double bid = 300, double ask = 100) => new(bar, bid, ask, 1, 0.05, 0.2, 1, 30, 100, SnapshotEvents: 1);

    static DepthBar Empty(int bar) => new(bar, null, null, 0);

    static DepthHistory History(int count, Func<string, int, DepthBar?> row) =>
        new(from c in TheBasket.Contracts from b in Enumerable.Range(1, count) let r = row(c.Token!, b) where r is not null select (c.Token!, r));

    static DepthDirectionWindow Window(DepthHistory history, int end, string name, IReadOnlySet<int>? zero) =>
        DepthSummaryCalculator.Direction(TheBasket, GridKind.Total, history, end, zero).Single(w => w.Window.Name == name);

    [Fact]
    public void OneTradeClosingTwoBars_IsVerified_AndNothingElseIs()
    {
        Assert.Equal([185], ZeroDurationBars.Verified(Bars(190, 185)));
        Assert.Equal([5, 6], ZeroDurationBars.Verified(Bars(8, 5, 6)).Order());                       // one trade closing three bars

        var b = Bars(8, 5);
        BarFormation Five() => b[4];
        Assert.Empty(ZeroDurationBars.Verified(b.Where(x => x.BarSeq != 4)));                          // previous bar missing
        Assert.Empty(ZeroDurationBars.Verified(b.Select(x => x.BarSeq == 5 ? Five() with { FirstSourceTickId = 999, LastSourceTickId = 999 } : x)));   // another tick
        Assert.Empty(ZeroDurationBars.Verified(b.Select(x => x.BarSeq == 5 ? Five() with { LastSourceTickId = Five().LastSourceTickId + 1 } : x)));    // more than one tick
        Assert.Empty(ZeroDurationBars.Verified(b.Select(x => x.BarSeq == 5 ? Five() with { DurationSeconds = 0.001 } : x)));
        Assert.Empty(ZeroDurationBars.Verified(b.Select(x => x.BarSeq == 5 ? Five() with { Start = Five().Start.AddSeconds(-1), End = Five().End.AddSeconds(-1) } : x)));   // not the previous end
        Assert.Empty(ZeroDurationBars.Verified([new BarFormation(1, T0, T0, 0d, 1000, 1000)]));        // a first bar has nothing to prove it
    }

    [Theory]
    [InlineData("5 Bars", 186)]
    [InlineData("10 Bars", 190)]
    [InlineData("50 Bars", 200)]
    [InlineData("100 Bars", 200)]
    [InlineData("Day", 200)]
    public void AnEmptyVerifiedBar_NoLongerBlanksTheWindow_AndAddsNothing(string name, int end)
    {
        var zero = ZeroDurationBars.Verified(Bars(end, 185));
        var history = History(end, (_, b) => b == 185 ? Empty(b) : Good(b));

        var before = Window(history, end, name, null);
        Assert.Null(before.Direction.Raw);
        Assert.Null(before.MicroDev5Dir.Raw);

        var after = Window(history, end, name, zero);
        var bars = after.Window.Bars ?? end;
        Assert.NotNull(after.Direction.Raw);
        Assert.NotNull(after.MicroDev5Dir.Raw);
        Assert.Equal((5, 5, 10), (after.CeContracts, after.PeContracts, after.MicroDev5Contracts));
        Assert.Equal(10 * (bars - 1), after.DepthEvents);                                              // one event per contract and real bar: nothing invented or repeated
        Assert.Equal([185], after.ZeroDurationNotRequired!);
        Assert.EndsWith("1 zero-duration", after.Text);
        Assert.Empty(after.IssuesOf(DepthFamily.DepthL5));
    }

    [Fact]
    public void EventsInsideAZeroDurationBar_ArePooledExactlyOnce()
    {
        var zero = ZeroDurationBars.Verified(Bars(5, 5));
        var history = History(5, (t, b) => b == 5 ? Good(b, t.StartsWith("CE") ? 900 : 300, 100) : Good(b));
        var w = Window(history, 5, "5 Bars", zero);
        Assert.Equal(50, w.DepthEvents);
        Assert.Empty(w.ZeroDurationNotRequired!);
        Assert.Equal(Window(history, 5, "5 Bars", null).Direction.Raw, w.Direction.Raw);
        Assert.Equal((4 * 300 + 900 - 500d) / (4 * 300 + 900 + 500) - 0.5, w.Direction.Raw!.Value, 12);
    }

    public static TheoryData<DepthBar?> NotEmpty => new()
    {
        (DepthBar?)null,                                                          // no stored / attested row
        new DepthBar(5, null, null, 0, SnapshotEvents: 1, InvalidSnapshots: 1),
        new DepthBar(5, null, null, 0, FeedGaps: 1),
        new DepthBar(5, null, null, 0, NoDepthEvents: 1),
        new DepthBar(5, null, null, 0, RepeatsIgnored: 1),
        new DepthBar(5, null, null, 0, SnapshotEvents: 1),
        new DepthBar(5, 300, 100, 0),                                             // sums without events: inconsistent
    };

    [Theory]
    [MemberData(nameof(NotEmpty))]
    public void AMissingOrDefectiveRow_StillExcludesTheContract_EvenInAZeroDurationBar(DepthBar? bad)
    {
        var zero = ZeroDurationBars.Verified(Bars(5, 5));
        var w = Window(History(5, (t, b) => b == 5 && t.StartsWith("CE") ? bad : b == 5 ? Empty(b) : Good(b)), 5, "5 Bars", zero);
        Assert.Null(w.Direction.Raw);
        Assert.Null(w.MicroDev5Dir.Raw);
        Assert.Equal((0, 5), (w.CeContracts, w.PeContracts));
    }

    [Fact]
    public void AWithheldRow_StillExcludes()
    {
        var zero = ZeroDurationBars.Verified(Bars(5, 5));
        var history = new DepthHistory(from c in TheBasket.Contracts from b in Enumerable.Range(1, 4) select (c.Token!, Good(b)),
            TheBasket.Contracts.Select(c => (c.Token!, 5, "marked unverified")));
        var w = Window(history, 5, "5 Bars", zero);
        Assert.Equal((0, 0), (w.CeContracts, w.PeContracts));
        Assert.Contains("marked unverified", w.Unavailable(DepthFamily.DepthL5));
    }

    [Fact]
    public void PositiveDurationBars_KeepTheEveryBarRule()
    {
        var zero = ZeroDurationBars.Verified(Bars(10, 8));
        var history = History(10, (t, b) => b == 8 || (b == 7 && t.StartsWith("CE")) ? Empty(b) : Good(b));
        var w = Window(history, 10, "10 Bars", zero);
        Assert.Equal((0, 5), (w.CeContracts, w.PeContracts));
        var issue = w.IssuesOf(DepthFamily.DepthL5).First();
        Assert.Contains($"{DepthCause.NoMessage}: 1 bar (7)", issue.ToString());                      // only the real hole is named
        Assert.Equal((9, 8), (issue.ExpectedBars, issue.QualifyingBars));
    }

    [Fact]
    public void AWindowWithoutAnyRealObservation_IsUnavailable()
    {
        var zero = new HashSet<int> { 1, 2, 3, 4, 5 };
        var w = Window(History(5, (_, b) => Empty(b)), 5, "5 Bars", zero);
        Assert.Null(w.Direction.Raw);
        Assert.Equal((0, 0), (w.CeContracts, w.PeContracts));
    }
}
