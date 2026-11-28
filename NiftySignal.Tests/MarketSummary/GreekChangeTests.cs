using NiftySignal.MarketSummary;

namespace NiftySignal.Tests.MarketSummary;

/// <summary>Owner decision 2026-11-28: IV / Delta / Vega direction = mean of each contract's own percentage change (CE) − the same mean for PE, between the exact boundaries end of bar B−N and end of bar B.</summary>
public class GreekChangeTests
{
    static readonly DateOnly Expiry = new(2026, 12, 1);
    static readonly IReadOnlyList<ListedStrike> Listed = Enumerable.Range(0, 11).Select(i => 25_750d + i * 50).Select(x => new ListedStrike(x, $"CE{x:0}", $"PE{x:0}")).ToList();
    static Basket Five(double centre = 26_000, int shift = 0) => BasketResolver.Resolve(Expiry, centre, Listed, shift);

    sealed record Point(double? Iv, double? Delta, double? Vega);

    /// <summary>A bar whose start and end values are given separately, so a test can tell which boundary was used.</summary>
    static ContractBar Bar(int seq, string token, Point start, Point end) =>
        new(seq, token, token.StartsWith("CE", StringComparison.Ordinal), 100, 105, 500, 20, 100, 90, 10, 10, 1000, 1010,
            start.Iv, end.Iv, start.Delta, end.Delta, start.Vega, end.Vega, 0.1, 0.2, 10, 10, 50);

    /// <summary>Bars 1..<paramref name="bars"/> of every listed contract: <paramref name="value"/> is the value at the END of a bar (bar 0 = session start).</summary>
    static ContractHistory History(int bars, Func<string, int, Point> value, Func<string, int, bool>? skip = null)
    {
        var all = new List<ContractBar>();
        foreach (var token in Listed.SelectMany(l => new[] { l.CeToken!, l.PeToken! }))
            for (var seq = 1; seq <= bars; seq++)
                if (skip?.Invoke(token, seq) != true) all.Add(Bar(seq, token, value(token, seq - 1), value(token, seq)));
        return new ContractHistory(all, Enumerable.Range(1, bars).ToDictionary(i => i, _ => 30d));
    }

    static string[] Calls(Basket b) => b.Contracts.Where(c => c.IsCall).Select(c => c.Token!).ToArray();
    static string[] Puts(Basket b) => b.Contracts.Where(c => !c.IsCall).Select(c => c.Token!).ToArray();

    static WindowSummary Row(Basket b, ContractHistory h, int end, string window = "5 Bars") =>
        OptionSummaryCalculator.Compute(b, GridKind.Total, h, end).Rows.Single(r => r.Window.Name == window);

    [Fact]
    public void Iv_IsTheMeanOfEachContractsPercentageChange_NotARatioOfSums()
    {
        var b = Five();
        // the owner's example, with deliberately unequal starting values so that a ratio of sums gives another number
        var ceStart = new[] { 13d, 20, 10, 25, 40 };
        var cePct = new[] { 500d / 130d, 5, 2, 4, 1 };
        var peStart = new[] { 50d, 12, 18, 11, 33 };
        var pePct = new[] { 1d, 2, -1, 3, 0 };
        Point Value(string token, int bar)
        {
            var i = Array.IndexOf(Calls(b), token);
            var j = Array.IndexOf(Puts(b), token);
            var (start, pct) = i >= 0 ? (ceStart[i], cePct[i]) : j >= 0 ? (peStart[j], pePct[j]) : (15d, 0d);
            return new(bar >= 6 ? start * (1 + pct / 100d) : start, 0.5, 10);
        }

        var row = Row(b, History(10, Value), 10);
        var g = row.Greeks!.Iv;
        Assert.Equal(cePct.Average(), g.Ce.Change.Raw!.Value, 9);
        Assert.Equal(1d, g.Pe.Change.Raw!.Value, 9);
        Assert.Equal(cePct.Average() - 1d, row.Direction!.Iv.Raw!.Value, 9);
        Assert.Equal(2.1692, row.Direction.Iv.Raw!.Value, 4);
        Assert.Equal(row.Direction.Iv.Raw!.Value, row.Direction.Iv.Ratio!.Value, 9);              // already a percentage: nothing is multiplied by 100 again
        var ratioOfSums = 100d * ceStart.Select((s, i) => s * cePct[i] / 100d).Sum() / ceStart.Sum() - 100d * peStart.Select((s, i) => s * pePct[i] / 100d).Sum() / peStart.Sum();
        Assert.NotEqual(Math.Round(ratioOfSums, 4), Math.Round(row.Direction.Iv.Raw!.Value, 4));
        Assert.Equal(CoverageStatus.Full, g.Status);
        Assert.Equal((5, 10), (row.Greeks.StartBar, row.Greeks.EndBar));
    }

    [Fact]
    public void Delta_UsesTheMagnitude_SoAFallingPutMagnitudeIsNegative()
    {
        var b = Five();
        var h = History(10, (t, bar) => t.StartsWith("CE", StringComparison.Ordinal) ? new(12, bar >= 6 ? 0.55 : 0.50, 10) : new(12, bar >= 6 ? -0.45 : -0.50, 10));
        var row = Row(b, h, 10);
        Assert.Equal(10d, row.Greeks!.Delta.Ce.Change.Raw!.Value, 9);
        Assert.Equal(-10d, row.Greeks.Delta.Pe.Change.Raw!.Value, 9);
        Assert.Equal(20d, row.Direction!.Delta.Raw!.Value, 9);
        Assert.Equal(-0.45, row.Pe!.DeltaLevel!.Value, 12);                                      // the stored level keeps its sign
    }

    [Fact]
    public void Vega_IsCeMinusPe_AndEveryStrikeHasTheSameWeight()
    {
        var b = Five();
        var h = History(10, (t, bar) =>
        {
            var start = 1d + Array.IndexOf(Listed.SelectMany(l => new[] { l.CeToken!, l.PeToken! }).ToArray(), t) * 7d;      // very unequal starting vegas
            return new(12, 0.5, bar >= 6 ? start * (t.StartsWith("CE", StringComparison.Ordinal) ? 1.10 : 0.95) : start);
        });
        Assert.Equal(15d, Row(b, h, 10).Direction!.Vega.Raw!.Value, 9);
    }

    [Fact]
    public void Window_ComparesTheEndOfBarBMinusN_NotPerBarChanges_AndDayStartsAtTheSessionStart()
    {
        var b = Five();
        // CE value at the end of bar k = 100 + 10k, PE constant: per-bar percentages differ from the endpoint percentage
        var h = History(12, (t, bar) => new(t.StartsWith("CE", StringComparison.Ordinal) ? 100 + 10 * bar : 50, 0.5, 10));
        Assert.Equal(100d * (220 - 170) / 170, Row(b, h, 12).Direction!.Iv.Raw!.Value, 9);       // end of bar 7 -> end of bar 12
        Assert.Equal(100d * (220 - 120) / 120, Row(b, h, 12, "10 Bars").Direction!.Iv.Raw!.Value, 9);
        var day = Row(b, h, 12, "Day");
        Assert.Equal(120d, day.Direction!.Iv.Raw!.Value, 9);                                     // 100 (start of bar 1) -> 220
        Assert.Equal(0, day.Greeks!.StartBar);
        Assert.Equal(100d * (150 - 100) / 100, Row(b, h, 5).Direction!.Iv.Raw!.Value, 9);       // N = B: the boundary "end of bar 0" is the session start
        Assert.Null(Row(b, h, 12, "50 Bars").Greeks);                                           // not enough completed bars
    }

    [Fact]
    public void MissingBoundaryRow_ExcludesTheContract_NeverBridgedFromTheNextBarsStart()
    {
        var b = Five();
        var gone = Calls(b)[0];
        var h = History(10, (t, bar) => new(10 + bar, 0.5, 10), skip: (t, seq) => t == gone && seq == 5);       // bar B-N of the 5-bar window
        var g = Row(b, h, 10).Greeks!.Iv;
        Assert.Equal((4, 5, 5, 5), (g.Ce.Valid, g.Ce.Expected, g.Pe.Valid, g.Pe.Expected));
        Assert.Equal(CoverageStatus.Partial, g.Status);
        Assert.Contains("start boundary bar 5", Assert.Single(g.Ce.Excluded));
        Assert.Contains(gone, g.Ce.Excluded[0]);
        Assert.NotNull(g.Direction.Raw);
        // a hole strictly inside the window does not matter: only the two boundaries are read
        var inside = History(10, (t, bar) => new(10 + bar, 0.5, 10), skip: (t, seq) => t == gone && seq == 8);
        Assert.Equal(CoverageStatus.Full, Row(b, inside, 10).Greeks!.Iv.Status);
        // and a missing bar at the window's first bar (B-N+1) leaves the Greeks whole although the row's flow metrics lose the contract
        var first = History(10, (t, bar) => new(10 + bar, 0.5, 10), skip: (t, seq) => seq == 6);
        var row = Row(b, first, 10);
        Assert.Equal(CoverageStatus.Insufficient, row.Coverage.Status);
        Assert.Equal(CoverageStatus.Full, row.Greeks!.Iv.Status);
    }

    [Theory]
    [InlineData(0d, 5d, "start value")]
    [InlineData(-1d, 5d, "start value")]
    [InlineData(double.NaN, 5d, "non-finite")]
    [InlineData(double.PositiveInfinity, 5d, "non-finite")]
    [InlineData(null, 5d, "no value at the end of bar 5")]
    [InlineData(5d, double.NaN, "non-finite")]
    [InlineData(5d, null, "no value at the end of bar 10")]
    [InlineData(5d, -2d, "negative value")]
    public void InvalidEndpoints_ExcludeOnlyThatContract_WithTheReason(double? start, double? end, string reason)
    {
        var b = Five();
        var bad = Puts(b)[2];
        var h = History(10, (t, bar) => t == bad ? new(bar >= 6 ? end : start, 0.5, bar >= 6 ? end : start) : new(10, 0.5, 10));
        var greeks = Row(b, h, 10).Greeks!;
        foreach (var g in new[] { greeks.Iv, greeks.Vega })
        {
            Assert.Equal((5, 4), (g.Ce.Valid, g.Pe.Valid));
            Assert.Contains(reason, Assert.Single(g.Pe.Excluded));
            Assert.Equal(0d, g.Direction.Raw);                                                  // a genuine zero, distinct from unavailable
        }

        Assert.Equal(CoverageStatus.Full, greeks.Delta.Status);
    }

    [Fact]
    public void NearZeroDenominator_IsNotClampedOrDropped()
    {
        var b = Five();
        var tiny = Calls(b)[4];
        var h = History(10, (t, bar) => t == tiny ? new(10, bar >= 6 ? 0.01 : 0.00001, 10) : new(10, 0.5, 10));
        var d = Row(b, h, 10).Greeks!.Delta;
        Assert.Equal(5, d.Ce.Valid);
        Assert.Equal(99_900d / 5d, d.Ce.Change.Raw!.Value, 6);
    }

    [Fact]
    public void OneSideWithoutAnyValidContract_IsUnavailable_NeverZero()
    {
        var b = Five();
        var h = History(10, (t, bar) => t.StartsWith("PE", StringComparison.Ordinal) ? new(null, null, null) : new(10 + bar, 0.5, 10));
        var row = Row(b, h, 10);
        Assert.Null(row.Direction!.Iv.Raw);
        Assert.Equal(CoverageStatus.Insufficient, row.Greeks!.Iv.Status);
        Assert.Equal(5, row.Greeks.Iv.Pe.Excluded.Count);
        Assert.NotNull(row.Greeks.Iv.Ce.Change.Raw);
    }

    [Fact]
    public void ShiftedBaskets_UseTheirOwnExactContractsAtBothEnds_AndAnUnlistedSlotIsReported()
    {
        // the change of a contract depends on its strike, so each basket must read its own tokens
        double Pct(string t) => (double.Parse(t.AsSpan(2), System.Globalization.CultureInfo.InvariantCulture) - 25_750d) / 50d;
        var h = History(10, (t, bar) => new(t.StartsWith("CE", StringComparison.Ordinal) ? 10 * (bar >= 6 ? 1 + Pct(t) / 100d : 1) : 10, 0.5, 10));
        foreach (var (centre, shift, expected) in new[] { (26_000d, 0, 5d), (26_000d, -1, 4d), (26_000d, 1, 6d), (26_050d, 0, 6d) })      // the ATM moved: the same window re-read on the new basket
            Assert.Equal(expected, Row(Five(centre, shift), h, 10).Direction!.Iv.Raw!.Value, 9);
        var edge = Row(Five(25_800), h, 10).Greeks!.Iv;                                          // offset -2 would be 25700: not listed
        Assert.Equal((4, 5), (edge.Ce.Valid, edge.Ce.Expected));
        Assert.Contains("not resolved", Assert.Single(edge.Ce.Excluded));
    }

    // ---- Day window: each contract's first valid observation of the session (owner decision 2026-11-28, second) -----------------------------------------------------------------

    static readonly DateTimeOffset Open = new(2026, 11, 23, 3, 45, 0, TimeSpan.Zero);      // 09:15 IST

    /// <summary>Bars of every listed contract with separate start / end values, plus bar boundary times 60 s apart starting 2 s after the open.</summary>
    static ContractHistory Day(int bars, Func<string, int, (Point Start, Point End)> value, Func<string, int, bool>? skip = null)
    {
        var all = new List<ContractBar>();
        foreach (var token in Listed.SelectMany(l => new[] { l.CeToken!, l.PeToken! }))
            for (var seq = 1; seq <= bars; seq++)
                if (skip?.Invoke(token, seq) != true) { var (s, e) = value(token, seq); all.Add(Bar(seq, token, s, e)); }
        return new ContractHistory(all, Enumerable.Range(1, bars).ToDictionary(i => i, _ => 60d),
            Enumerable.Range(1, bars).ToDictionary(i => i, i => (Open.AddSeconds(2 + 60 * (i - 1)), Open.AddSeconds(2 + 60 * i))));
    }

    static readonly Point None = new(null, null, null);

    [Fact]
    public void Day_BaselineIsEachContractsFirstValidObservation_PerGreek()
    {
        var b = Five();
        var late = Calls(b)[0];
        // every contract opens at 10 / 0.5 / 20 and ends at 11 / 0.55 / 22 (+10 %), except one CE: no values at the open; IV appears at the end of bar 1, Delta at the start of bar 2, Vega at the end of bar 2
        var h = Day(4, (t, seq) =>
        {
            var normal = (Start: new Point(10, 0.5, 20), End: new Point(11, 0.55, 22));
            if (seq == 1) normal = (new(10, 0.5, 20), new(10.5, 0.52, 21));
            if (t != late) return normal;
            return seq switch
            {
                1 => (None, new(5, null, null)),
                2 => (new(6, 0.2, null), new(7, 0.25, 30)),
                _ => (new(7, 0.25, 30), new(8, 0.3, 33)),
            };
        });
        var greeks = Row(b, h, 4, "Day").Greeks!;
        Assert.True(greeks.SessionBaseline);
        Assert.Equal((4 * 10d + 100d * (8 - 5) / 5) / 5, greeks.Iv.Ce.Change.Raw!.Value, 9);
        Assert.Equal((4 * 10d + 100d * (0.3 - 0.2) / 0.2) / 5, greeks.Delta.Ce.Change.Raw!.Value, 9);
        Assert.Equal((4 * 10d + 100d * (33 - 30) / 30) / 5, greeks.Vega.Ce.Change.Raw!.Value, 9);
        Assert.Equal(10d, greeks.Iv.Pe.Change.Raw!.Value, 9);
        GreekBaseline Of(GreekChange g) => g.Ce.Baselines!.Single(x => x.Token == late);
        Assert.Equal((1, false, 5d), (Of(greeks.Iv).BarSeq, Of(greeks.Iv).AtBarStart, Of(greeks.Iv).Value));
        Assert.Equal((2, true, 0.2), (Of(greeks.Delta).BarSeq, Of(greeks.Delta).AtBarStart, Of(greeks.Delta).Value));
        Assert.Equal((2, false, 30d), (Of(greeks.Vega).BarSeq, Of(greeks.Vega).AtBarStart, Of(greeks.Vega).Value));
        Assert.Equal(TimeSpan.FromSeconds(62), Of(greeks.Iv).Delay);
        Assert.Equal(Open.AddSeconds(62), Of(greeks.Delta).At);
        Assert.True(Of(greeks.Iv).Delayed);
        Assert.Equal(1, greeks.Iv.Ce.Baselines!.Count(x => x.Delayed));
        Assert.All(greeks.Iv.Pe.Baselines!, x => { Assert.False(x.Delayed); Assert.Equal(TimeSpan.FromSeconds(2), x.Delay); });
    }

    [Fact]
    public void Day_BaselineStaysFrozen_AsBarsAreAdded_AndAfterARebuiltHistory()
    {
        var b = Five();
        (Point, Point) Value(string t, int seq) => seq == 1 ? (None, new(10, -0.4, 20)) : (new(10 + seq, -0.4 - seq / 100d, 20 + seq), new(11 + seq, -0.41 - seq / 100d, 21 + seq));
        var full = Day(12, Value);
        var first = Row(b, full, 3, "Day").Greeks!;
        foreach (var end in new[] { 3, 6, 12 })
        {
            // restart / recovery: a history rebuilt from only the rows up to this bar gives the same baselines and values as the longer one
            var rebuilt = Row(b, Day(end, Value), end, "Day").Greeks!;
            var grown = Row(b, full, end, "Day").Greeks!;
            Assert.Equal(first.Delta.Pe.Baselines, grown.Delta.Pe.Baselines);
            Assert.Equal(grown.Iv.Ce.Baselines, rebuilt.Iv.Ce.Baselines);
            Assert.Equal(grown.Iv.Direction, rebuilt.Iv.Direction);
            Assert.Equal(grown.Delta.Pe.Change, rebuilt.Delta.Pe.Change);
            Assert.Equal(100d * (0.41 + end / 100d - 0.4) / 0.4, grown.Delta.Pe.Change.Raw!.Value, 9);      // magnitude, not inverted
        }
    }

    [Fact]
    public void Day_AMissingRowBeforeTheBaseline_LeavesItUnestablished_UntilTheRowIsVerified()
    {
        var b = Five();
        var gone = Calls(b)[1];
        (Point, Point) Value(string t, int seq) => (new(10, 0.5, 20), new(12, 0.5, 20));
        var holed = Row(b, Day(5, Value, skip: (t, seq) => t == gone && seq == 1), 5, "Day").Greeks!.Iv;
        Assert.Equal(4, holed.Ce.Valid);
        Assert.Equal(4, holed.Ce.Baselines!.Count);
        Assert.Contains("no verified row for bar 1", Assert.Single(holed.Ce.Excluded));
        var healed = Row(b, Day(5, Value), 5, "Day").Greeks!.Iv;
        Assert.Equal(CoverageStatus.Full, healed.Status);
        // a hole after the baseline does not move it
        var after = Row(b, Day(5, Value, skip: (t, seq) => t == gone && seq == 3), 5, "Day").Greeks!.Iv;
        Assert.Equal(CoverageStatus.Full, after.Status);
    }

    [Fact]
    public void Day_NoValidObservation_OrOnlyAtTheEndBoundary_IsExcluded_NeverZero()
    {
        var b = Five();
        var never = Puts(b)[0];
        var atEnd = Puts(b)[1];
        var h = Day(3, (t, seq) =>
            t == never ? (new(0, 0, 0), new(double.NaN, null, -1)) :
            t == atEnd ? (None, seq == 3 ? new(9, 0.3, 15) : None) :
            (new(10, 0.5, 20), new(12, 0.6, 24)));
        var g = Row(b, h, 3, "Day").Greeks!.Iv;
        Assert.Equal((3, 4), (g.Pe.Valid, g.Pe.Baselines!.Count));
        Assert.Equal(20d, g.Pe.Change.Raw!.Value, 9);
        Assert.Contains(g.Pe.Excluded, x => x.Contains(never) && x.Contains("no valid observation in bars 1 to 3"));
        Assert.Contains(g.Pe.Excluded, x => x.Contains(atEnd) && x.Contains("end of bar 3 itself"));
        Assert.Equal((3, false), (g.Pe.Baselines!.Single(x => x.Token == atEnd).BarSeq, g.Pe.Baselines!.Single(x => x.Token == atEnd).AtBarStart));
    }

    [Fact]
    public void Day_Rule_DoesNotChangeTheFixedWindows_EvenWhenTheyReachBarOne()
    {
        var b = Five();
        var h = Day(5, (t, seq) => seq == 1 ? (None, new(10, 0.5, 20)) : (new(10, 0.5, 20), new(12, 0.6, 24)));
        var five = Row(b, h, 5).Greeks!;                                                      // 5 bars ending at bar 5: start boundary is the session start, exactly as before
        Assert.False(five.SessionBaseline);
        Assert.Null(five.Iv.Ce.Baselines);
        Assert.Equal(0, five.Iv.Valid);
        Assert.All(five.Iv.Ce.Excluded, x => Assert.Contains("no value at the session start", x));
        Assert.Equal(20d, Row(b, h, 5, "Day").Greeks!.Iv.Ce.Change.Raw!.Value, 9);
    }

    [Fact]
    public void SmallerGrids_ExpectTheirOwnContractCountPerSide()
    {
        var h = History(10, (t, bar) => new(10 + bar, 0.5, 10));
        foreach (var (kind, perSide) in new[] { (GridKind.Atm, 1), (GridKind.Itm, 2), (GridKind.Otm, 2), (GridKind.Total, 5) })
        {
            var g = OptionSummaryCalculator.Compute(Five(), kind, h, 10).Rows[0].Greeks!.Iv;
            Assert.Equal((perSide, perSide), (g.Ce.Valid, g.Ce.Expected));
        }
    }
}
