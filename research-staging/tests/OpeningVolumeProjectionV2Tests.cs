using NiftySignal.AdaptiveObserver;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Llm;

namespace NiftySignal.Tests.AdaptiveObserver;

public class OpeningVolumeProjectionV2Tests
{
    private const int Lot = 65;

    private static List<PriorSession> Sessions(int count, long opening = 400_000, long window = 2_200_000, int firstDay = 1)
        => Enumerable.Range(0, count).Select(i => new PriorSession(new DateOnly(2026, 8, 1).AddDays(firstDay - 1 + i), opening + i * 1_000, window + i * 10_000)).ToList();

    [Fact]
    public void M1_AppliesTheFormula_WithMediansOfThePriorSessions()
    {
        var prior = new List<PriorSession>
        {
            new(new(2026, 9, 1), 300_000, 2_000_000), new(new(2026, 9, 2), 400_000, 3_000_000), new(new(2026, 9, 3), 500_000, 2_500_000),
            new(new(2026, 9, 4), 200_000, 1_800_000), new(new(2026, 9, 7), 600_000, 2_200_000),
        };

        var d = OpeningVolumeProjectionV2.Compute(new(2026, 9, 8), 800_000, true, prior, OpeningVolumeProjectionV2.BetaM1, Lot);

        Assert.Equal("M1", d.Method);
        Assert.Equal(OpeningVolumeProjectionV2.StatusOk, d.MethodStatus);
        Assert.Equal(2_200_000d, d.Baseline);            // median of 1.8M, 2.0M, 2.2M, 2.5M, 3.0M
        Assert.Equal(400_000d, d.OpenRef);               // median of 200k, 300k, 400k, 500k, 600k
        Assert.Equal(2d, d.RelOpen);
        Assert.Equal(1.33d, d.Adj);                       // sqrt(2) = 1.414 is clamped to the upper bound
        Assert.True(d.ClampHit);
        Assert.Equal(2_200_000d / 110d * 1.33d, d.RawBar!.Value, 6);
        Assert.Equal((long)Math.Round(d.RawBar!.Value / Lot) * Lot, d.BaseBar);
        Assert.Equal(5, d.BaselineSessions.Count);
    }

    [Fact]
    public void M0_IgnoresTheOpening_AndRoundsToASingleLot()
    {
        var prior = Sessions(6);
        var low = OpeningVolumeProjectionV2.Compute(new(2026, 9, 8), 10_000, true, prior, OpeningVolumeProjectionV2.BetaM0, Lot);
        var high = OpeningVolumeProjectionV2.Compute(new(2026, 9, 8), 9_000_000, true, prior, OpeningVolumeProjectionV2.BetaM0, Lot);

        Assert.Equal(1d, low.Adj);
        Assert.False(low.ClampHit);
        Assert.Equal(low.BaseBar, high.BaseBar);
        Assert.Equal(0, low.BaseBar % Lot);
        Assert.True(Math.Abs(low.BaseBar - low.RawBar!.Value) <= Lot / 2d);          // one-lot rounding, not a 50-lot block
    }

    [Theory]
    [InlineData(10_000d, 0.75d, true)]
    [InlineData(1_000_000d, 1.33d, true)]
    [InlineData(400_000d, 1d, false)]
    public void TheOpeningAdjustment_IsClamped(double opening, double expectedAdj, bool clampHit)
    {
        var prior = Sessions(5, opening: 400_000);
        var d = OpeningVolumeProjectionV2.Compute(new(2026, 9, 8), (long)opening, true, prior, OpeningVolumeProjectionV2.BetaM1, Lot);

        Assert.Equal(expectedAdj, d.Adj!.Value, 2);
        Assert.Equal(clampHit, d.ClampHit);
    }

    [Fact]
    public void BelowTheMinimumHistory_TheStatusIsInsufficient_AndTheV1OutOfFoldValueIsTheFallback()
    {
        var prior = Sessions(4);
        var computed = OpeningVolumeProjectionV2.Compute(new(2026, 9, 10), 234_845, true, prior, OpeningVolumeProjectionV2.BetaM1, Lot);
        var resolved = OpeningVolumeProjectionV2.Resolve(new(2026, 9, 10), 234_845, true, prior, OpeningVolumeProjectionV2.BetaM1, Lot);

        Assert.Equal(OpeningVolumeProjectionV2.StatusInsufficientHistory, computed.MethodStatus);
        Assert.Equal(0, computed.BaseBar);
        Assert.Equal(OpeningVolumeProjectionV2.StatusInsufficientHistory, resolved.MethodStatus);
        Assert.Equal("V1_out_of_fold", resolved.FallbackSource);
        Assert.Equal(16_250, resolved.BaseBar);                   // 10 Sep out-of-fold value (the full-sample V1 export used 13,000)
    }

    [Fact]
    public void BelowTheMinimumHistory_ADateOutsideTheDiscoveryTable_FallsBackToTheLiveV1Value()
    {
        var resolved = OpeningVolumeProjectionV2.Resolve(new(2026, 10, 9), 657_865, true, Sessions(2), OpeningVolumeProjectionV2.BetaM0, Lot);

        Assert.Equal("V1_live", resolved.FallbackSource);
        Assert.Equal(OpeningVolumeProjectionV1.SelectBaseBarVolume(657_865, Lot), resolved.BaseBar);
    }

    [Fact]
    public void TheTradeDateItself_AndLaterSessions_CanNeverEnterTheBaseline()
    {
        var day = new DateOnly(2026, 9, 20);
        var before = Sessions(8, firstDay: 1);                                       // 1 Aug .. 8 Aug
        var withOwnAndFuture = before.Concat(new[]
        {
            new PriorSession(day, 9_999_999, 99_999_999),                              // the trade date's own volumes
            new PriorSession(day.AddDays(1), 9_999_999, 99_999_999),
            new PriorSession(day.AddDays(5), 1, 1),
        }).ToList();

        var clean = OpeningVolumeProjectionV2.Compute(day, 450_000, true, before, OpeningVolumeProjectionV2.BetaM1, Lot);
        var polluted = OpeningVolumeProjectionV2.Compute(day, 450_000, true, withOwnAndFuture, OpeningVolumeProjectionV2.BetaM1, Lot);
        var changedOwn = OpeningVolumeProjectionV2.Compute(day, 450_000, true, before.Concat(new[] { new PriorSession(day, 1, 1) }).ToList(), OpeningVolumeProjectionV2.BetaM1, Lot);

        Assert.Equal(clean, polluted, new BarSizeDecisionComparer());
        Assert.Equal(clean, changedOwn, new BarSizeDecisionComparer());
        Assert.All(polluted.BaselineSessions, s => Assert.True(s < day));
    }

    [Fact]
    public void OnlyTheLastTwentyPriorSessions_AreUsed()
    {
        var prior = Sessions(25);
        var d = OpeningVolumeProjectionV2.Compute(new(2026, 9, 20), 400_000, true, prior, OpeningVolumeProjectionV2.BetaM0, Lot);

        Assert.Equal(20, d.BaselineSessions.Count);
        Assert.Equal(prior[5].Date, d.BaselineSessions[0]);
        Assert.Equal(prior[24].Date, d.BaselineSessions[^1]);
    }

    [Fact]
    public void AnEvenNumberOfSessions_UsesTheMeanOfTheTwoMiddleValues()
    {
        Assert.Equal(2.5d, OpeningVolumeProjectionV2.Median(new[] { 4d, 1d, 3d, 2d }));
        Assert.Equal(3d, OpeningVolumeProjectionV2.Median(new[] { 5d, 1d, 3d }));
    }

    [Fact]
    public void AnUncoveredOpening_UsesThePriorMedian_AndIsFlagged()
    {
        var prior = Sessions(6, opening: 400_000);
        var d = OpeningVolumeProjectionV2.Compute(new(2026, 9, 8), 12_345, false, prior, OpeningVolumeProjectionV2.BetaM1, Lot);

        Assert.True(d.OpeningFallback);
        Assert.Equal(1d, d.RelOpen);
        Assert.Equal(1d, d.Adj);
        Assert.Equal((long)d.OpenRef!.Value, d.OpeningVolume);
    }

    [Fact]
    public void OnlyThePreRegisteredBetasAreAccepted()
        => Assert.Throws<ArgumentOutOfRangeException>(() => OpeningVolumeProjectionV2.Compute(new(2026, 9, 8), 1, true, Sessions(6), 0.3d, Lot));

    [Fact]
    public void TheVolumeHistoryFile_RoundTrips_AndOnlyFullyCoveredCompleteSessionsEnterABaseline()
    {
        var ok = new VolumeHistoryRow(new(2026, 9, 8), "T1", "NIFTY29SEP26F", new(2026, 9, 29), 65, 303_940, 1_512_290, 251_160, 2_067_390, 15, 375, "09:15:00", "15:29:59", 20_726);
        var partial = ok with { Date = new(2026, 9, 4), OpeningVolume = 24_245, OpeningCoverageMinutes = 5, FirstTickIst = "09:25:00" };
        var path = Path.Combine(Path.GetTempPath(), $"vh-{Guid.NewGuid():N}.csv");
        try
        {
            File.WriteAllText(path, VolumeHistory.ToCsv(new[] { ok, partial }));
            var back = VolumeHistory.ReadCsv(path);

            Assert.Equal(new[] { partial, ok }, back);
            Assert.Equal(new[] { new PriorSession(ok.Date, 303_940, 1_512_290) }, VolumeHistory.Eligible(back));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void BarScale_OneLeavesTheDecisionsBarUntouched_AndOtherScalesMultiplyTheRawTargetThenRoundToALot()
    {
        var prior = Sessions(8);
        var m1 = OpeningVolumeProjectionV2.Compute(new(2026, 9, 20), 450_000, true, prior, OpeningVolumeProjectionV2.BetaM1, Lot);

        var one = OpeningVolumeProjectionV2.ApplyScale(m1, 1.0d, Lot);
        var quarter = OpeningVolumeProjectionV2.ApplyScale(m1, 0.25d, Lot);
        var half = OpeningVolumeProjectionV2.ApplyScale(m1, 0.5d, Lot);

        Assert.Equal(m1.BaseBar, one.BaseBar);
        Assert.Equal(m1.RawBar, one.TargetBeforeScale);
        Assert.Equal((long)Math.Round(m1.RawBar!.Value * 0.25d / Lot) * Lot, quarter.BaseBar);
        Assert.Equal((long)Math.Round(m1.RawBar!.Value * 0.5d / Lot) * Lot, half.BaseBar);
        Assert.Equal(0, quarter.BaseBar % Lot);
        Assert.Equal(m1.RawBar!.Value * 0.25d, quarter.TargetAfterScale!.Value, 9);
        Assert.Equal(m1.BaselineSessions, quarter.BaselineSessions);                  // a constant adds no information: same inputs
    }

    [Fact]
    public void BarScale_AppliesToTheV1FallbackValue_WhenHistoryIsInsufficient()
    {
        var resolved = OpeningVolumeProjectionV2.Resolve(new(2026, 9, 10), 234_845, true, Sessions(2), OpeningVolumeProjectionV2.BetaM1, Lot);   // out-of-fold 16,250
        var half = OpeningVolumeProjectionV2.ApplyScale(resolved, 0.5d, Lot);

        Assert.Equal(16_250d, half.TargetBeforeScale);
        Assert.Equal((long)Math.Round(16_250d * 0.5d / Lot) * Lot, half.BaseBar);
        Assert.Equal(OpeningVolumeProjectionV2.StatusInsufficientHistory, half.MethodStatus);
        Assert.Equal(resolved.BaseBar, OpeningVolumeProjectionV2.ApplyScale(resolved, 1.0d, Lot).BaseBar);
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(-1d)]
    [InlineData(double.NaN)]
    public void BarScale_MustBePositiveAndFinite(double scale)
        => Assert.Throws<ArgumentOutOfRangeException>(() => OpeningVolumeProjectionV2.ApplyScale(OpeningVolumeProjectionV2.Compute(new(2026, 9, 20), 450_000, true, Sessions(8), OpeningVolumeProjectionV2.BetaM1, Lot), scale, Lot));

    [Fact]
    public void TheSealedSessionGuard_RefusesDatesAfter2026_10_01_UnlessTheEnvironmentVariableIsSet()
    {
        Func<string, string?> none = _ => null;
        Func<string, string?> set = name => name == DayCsvExport.SealedSessionGuard.EnvVar ? "1" : null;

        DayCsvExport.SealedSessionGuard.Require(new DateOnly(2026, 10, 1), none);                      // last development session is allowed
        DayCsvExport.SealedSessionGuard.Require(new DateOnly(2026, 9, 8), none);
        foreach (var sealedDay in new[] { new DateOnly(2026, 10, 2), new DateOnly(2026, 10, 5), new DateOnly(2026, 10, 9) })
        {
            Assert.Throws<InvalidOperationException>(() => DayCsvExport.SealedSessionGuard.Require(sealedDay, none));
            DayCsvExport.SealedSessionGuard.Require(sealedDay, set);
        }

        Assert.Throws<InvalidOperationException>(() => DayCsvExport.SealedSessionGuard.RequireHistory(new[] { new DateOnly(2026, 9, 8), new DateOnly(2026, 10, 5) }, none));
        DayCsvExport.SealedSessionGuard.RequireHistory(new[] { new DateOnly(2026, 9, 8), new DateOnly(2026, 10, 1) }, none);
    }

    [Fact]
    public void BarScale_NeedsTheM1Method_ASessionDate_AndADevelopmentOnlyHistory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"vh-{Guid.NewGuid():N}.csv");
        try
        {
            File.WriteAllText(path, VolumeHistory.ToCsv(new[] { new VolumeHistoryRow(new(2026, 9, 8), "T1", "F", new(2026, 9, 29), 65, 300_000, 1_500_000, 250_000, 2_000_000, 15, 375, "09:15:00", "15:29:59", 1000) }));

            Assert.Throws<ArgumentException>(() => DayCsvExport.BarSizing.Parse("M0", path, 0.5d, new DateOnly(2026, 9, 9)));
            Assert.Throws<ArgumentException>(() => DayCsvExport.BarSizing.Parse("M1", path, 0.5d, null));
            Assert.Throws<InvalidOperationException>(() => DayCsvExport.BarSizing.Parse("M1", path, 0.5d, new DateOnly(2026, 10, 5)));
            var ok = DayCsvExport.BarSizing.Parse("M1", path, 0.5d, new DateOnly(2026, 9, 9));
            Assert.True(ok.ScaleGiven);
            Assert.Equal(0.5d, ok.Scale);
            Assert.False(DayCsvExport.BarSizing.Parse("M1", path).ScaleGiven);                      // default: unchanged behaviour
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class BarSizeDecisionComparer : IEqualityComparer<BarSizeDecision>
    {
        public bool Equals(BarSizeDecision? x, BarSizeDecision? y)
            => x is not null && y is not null && x.BaseBar == y.BaseBar && x.Baseline == y.Baseline && x.OpenRef == y.OpenRef && x.Adj == y.Adj && x.RawBar == y.RawBar
               && x.BaselineSessions.SequenceEqual(y.BaselineSessions) && x.MethodStatus == y.MethodStatus;

        public int GetHashCode(BarSizeDecision obj) => obj.BaseBar.GetHashCode();
    }
}
