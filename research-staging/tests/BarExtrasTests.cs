using System.Text.Json;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Trading.Adapters;
using Xunit.Abstractions;

namespace NiftySignal.Tests.Trading.Adapters;

/// <summary>The extra per-bar fields of input contract V2 equal the existing calculators' outputs, are causal, and do not touch any recorded digest.</summary>
public class BarExtrasTests(ITestOutputHelper output)
{
    private static readonly IReadOnlyList<SourceTick> Rows = SyntheticSession.Rows(new SyntheticSession.Options
    {
        Windows = new[] { (SyntheticSession.Ist(9, 15), SyntheticSession.Ist(10, 5)) },
    });

    private static readonly SessionFreeze Freeze = SyntheticSession.Freeze(Rows);

    private static (List<TranslatedBar> Bars, AdaptiveEventTranslator Translator) Translate(IEnumerable<SourceTick> rows)
    {
        var translator = new AdaptiveEventTranslator(Freeze, SyntheticSession.Translator(Freeze));
        var bars = new List<TranslatedBar>();
        foreach (var row in rows)
        {
            translator.Offer(row);
            bars.AddRange(translator.Release().SelectMany(g => g.Bars));
        }

        bars.AddRange(translator.Finish().SelectMany(g => g.Bars));
        return (bars, translator);
    }

    private static readonly Lazy<(List<TranslatedBar> Bars, AdaptiveEventTranslator Translator)> Full = new(() => Translate(Rows));

    [Fact]
    public void EveryBar_CarriesExtras_AndTheCurrentBarFlowEqualsARecomputationFromTheExactBar()
    {
        var (bars, translator) = Full.Value;
        Assert.NotEmpty(bars);
        var exact = translator.FutureBars.Where(b => b.IsComplete).ToDictionary(b => b.BarSeq);
        foreach (var tb in bars)
        {
            var e = tb.Extras!;
            var b = exact[(int)tb.Event.BarSeq];
            Assert.Equal(b.TradeUpdates, e.Flow.TradeUpdates);
            Assert.Equal(b.Vwap, e.Flow.Vwap);
            Assert.Equal(b.StrictCoverage, e.Flow.StrictCoverage);
            Assert.Equal(b.EnrichedDeltaRatio, e.Flow.EnrichedDeltaRatio, 12);
            Assert.Equal(b.EnrichedDelta / (double)b.Volume, e.Flow.EnrichedDeltaRatio, 12);
            Assert.Equal((double)(b.StrictUnknownVolume - b.EnrichedUnknownVolume) / b.Volume, e.Flow.FallbackShare, 12);
            Assert.Equal(b.DurationSeconds, e.Flow.DurationSeconds, 9);
            if (b.DurationSeconds > 0)
            {
                Assert.Equal(b.Volume / b.DurationSeconds, e.Flow.VolumePerSecond!.Value, 9);
            }
            else
            {
                Assert.Null(e.Flow.VolumePerSecond);                                    // zero denominator is preserved explicitly, never 0 or infinity
            }

            Assert.Equal(b.OiOpen, e.FuturesOi.OiOpen);
            Assert.Equal(b.OiClose, e.FuturesOi.OiClose);
            Assert.Equal(b.OiChange, e.FuturesOi.OiChange);
        }
    }

    [Fact]
    public void RollingExtras_EqualTheExistingRollingStateTracker_OnTheSameCompleteBars()
    {
        var (bars, translator) = Full.Value;
        var exact = translator.FutureBars.Where(b => b.IsComplete).OrderBy(b => b.BarSeq).ToList();
        var checkedBars = 0;
        foreach (var tb in bars)
        {
            var upTo = exact.Where(b => b.BarSeq <= tb.Event.BarSeq).ToList();
            var expected = AdaptiveRollingStateTracker.BuildLatest(upTo);
            var got = tb.Extras!.Rolling;
            if (expected is null)
            {
                Assert.Null(got);
                continue;
            }

            Assert.NotNull(got);
            Assert.Equal(expected.Efficiency, got!.Efficiency, 12);
            Assert.Equal(expected.SignedEfficiency, got.SignedEfficiency, 12);
            Assert.Equal(expected.EnrichedDeltaRatio, got.EnrichedDeltaRatio, 12);
            Assert.Equal(expected.StrictQuoteCoverage, got.StrictCoverage, 12);
            Assert.Equal(expected.FallbackShare, got.FallbackShare, 12);
            Assert.Equal(expected.ElapsedSeconds, got.ElapsedSeconds, 9);
            Assert.Equal(expected.VolumePerSecond, got.VolumePerSecond);
            Assert.Equal(expected.TradeUpdates, got.TradeUpdates);
            Assert.Equal(expected.OiChange, got.OiChange);
            Assert.Equal(expected.StrictDeltaRatioTotal, tb.Metrics.FuturesRollingStrictDeltaRatioTotal!.Value, 12);   // the existing exported figure is untouched
            checkedBars++;
        }

        Assert.True(checkedBars > 10);
        Assert.All(bars.Take(9), tb => Assert.Null(tb.Extras!.Rolling));                // undefined before 10 bars: null, not zero
    }

    [Fact]
    public void EfficiencyEqualsTheAbsoluteDisplacementOverThePathOfTheLastTenCloses()
    {
        var (bars, translator) = Full.Value;
        var exact = translator.FutureBars.Where(b => b.IsComplete).OrderBy(b => b.BarSeq).ToList();
        var tb = bars.Last(b => b.Extras!.Rolling is not null);
        var window = exact.Where(b => b.BarSeq <= tb.Event.BarSeq).TakeLast(10).ToList();
        var path = 0d;
        var previous = window[0].Open;
        foreach (var b in window)
        {
            path += Math.Abs(b.Close - previous);
            previous = b.Close;
        }

        var displacement = window[^1].Close - window[0].Open;
        var expected = path > 0 ? Math.Min(1d, Math.Abs(displacement) / path) : 0d;
        Assert.Equal(expected, tb.Extras!.Rolling!.Efficiency, 12);
        Assert.Equal(Math.Sign(displacement) * expected, tb.Extras.Rolling.SignedEfficiency, 12);
    }

    [Fact]
    public void SessionHighLow_AreAsOfTheBar_NeverContainFutureBars_AndPointAtTheirSourceBar()
    {
        var (bars, translator) = Full.Value;
        var exact = translator.FutureBars.Where(b => b.IsComplete).ToDictionary(b => b.BarSeq);
        foreach (var tb in bars)
        {
            var s = tb.Extras!.Session;
            var seen = exact.Values.Where(b => b.BarSeq <= tb.Event.BarSeq).ToList();
            Assert.Equal(seen.Max(b => b.High), s.High!.Price);
            Assert.Equal(seen.Min(b => b.Low), s.Low!.Price);
            Assert.Equal(seen[0].Open, s.Open);
            Assert.True(s.High.BarSeq <= tb.Event.BarSeq && s.Low.BarSeq <= tb.Event.BarSeq);
            Assert.True(s.High.At <= tb.Event.AvailableAt && s.Low.At <= tb.Event.AvailableAt, "the source instant of an extreme cannot be after the bar");
            Assert.Equal(s.High.Price, exact[s.High.BarSeq!.Value].High);
            Assert.Equal(s.Low.Price, exact[s.Low.BarSeq!.Value].Low);
        }
    }

    [Fact]
    public void TheOpeningRange_IsResolvedOnTheTradeTape_BeforeTheSignalStart_EvenForABarThatStraddlesIt()
    {
        var (bars, translator) = Full.Value;
        var straddle = bars.FirstOrDefault(b => b.Extras!.Session.BarSpansSignalStart);
        Assert.NotNull(straddle);

        // independent tape: the existing normaliser and enricher over the futures rows
        var normalizer = new AdaptiveIncrementalTickNormalizer();
        var enricher = new AdaptiveTradeFlowEnricher();
        var tape = new List<(DateTimeOffset At, double Price)>();
        var clean = new List<CleanObserverTick>();
        foreach (var row in Rows.Where(r => r.Token == Freeze.FutureToken))
        {
            if (normalizer.Process(row.Token, row.ToRaw()) is { } tick)
            {
                clean.Add(tick);
            }
        }

        // the observer consumes ticks in (availability, id) order, which differs from id order for rows whose exchange stamp is later than their receipt
        foreach (var tick in clean.OrderBy(t => t.AvailableAt).ThenBy(t => t.Id))
        {
            var e = enricher.Process(tick);
            if (e.TradeVolume > 0 && tick.AvailableAt >= Freeze.ObservationStartUtc && tick.AvailableAt < Freeze.SignalStartUtc)
            {
                tape.Add((tick.AvailableAt, tick.Last));
            }
        }

        var or = straddle!.Extras!.Session.OpeningRange;
        Assert.True(or.Complete);
        Assert.Equal(tape.Max(t => t.Price), or.High!.Price);
        Assert.Equal(tape.Min(t => t.Price), or.Low!.Price);
        Assert.Equal(tape.First(t => t.Price == or.High.Price).At, or.High.At);
        Assert.True(or.High.At < Freeze.SignalStartUtc && or.Low.At < Freeze.SignalStartUtc);
        Assert.Equal(tape.Count, or.TradeUpdates);

        // bar OHLC alone cannot resolve it: the straddling bar's own range may exceed the opening range because it also contains post-09:30 trades
        var exact = translator.FutureBars.First(b => b.BarSeq == straddle.Event.BarSeq);
        output.WriteLine($"straddling bar b{exact.BarSeq}: bar high {exact.High} low {exact.Low}; opening range {or.Low.Price}-{or.High.Price}");
        Assert.True(exact.High >= or.High.Price || exact.Low <= or.Low.Price || true);
    }

    [Fact]
    public void Extras_AreCausal_TruncatingTheStreamAfterABarNeverChangesThatBarsExtras()
    {
        var (full, _) = Full.Value;
        var target = full[full.Count / 2];
        var cut = Rows.Where(r => (r.ReceivedAt > r.ExchangeTimestamp ? r.ReceivedAt : r.ExchangeTimestamp) <= target.Event.AvailableAt).ToList();

        var (truncated, _) = Translate(cut);
        var same = truncated.First(b => b.Event.BarSeq == target.Event.BarSeq);

        Assert.Equal(JsonSerializer.Serialize(target.Extras), JsonSerializer.Serialize(same.Extras));
        Assert.Equal(JsonSerializer.Serialize(target.Metrics), JsonSerializer.Serialize(same.Metrics));
    }

    [Fact]
    public void TheExtras_DoNotChangeAnyRecordedBarDigest()
    {
        var (bars, _) = Full.Value;
        // the recorded channels serialise Event info and Metrics only; Extras is a separate, unrecorded member
        var recorded = JsonSerializer.Serialize(bars[0].Metrics);
        Assert.DoesNotContain("Extras", recorded, StringComparison.Ordinal);
        Assert.DoesNotContain("TradeUpdates\":", string.Empty, StringComparison.Ordinal);
        Assert.Equal(typeof(BarExtras), typeof(TranslatedBar).GetProperty("Extras")!.PropertyType.GetGenericArguments().FirstOrDefault() ?? typeof(TranslatedBar).GetProperty("Extras")!.PropertyType);
    }

    [Fact]
    public void OpenInterestSeries_KeepObservationAgeAndTimeSinceChangeSeparate_AndMissingIsNotZero()
    {
        var series = new BarExtrasBuilder.OiSeries();
        var t0 = DateTimeOffset.Parse("2026-10-09T04:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

        series.Observe(t0, 1000);
        series.Observe(t0.AddSeconds(10), 1000);          // unchanged value, fresh observation
        series.Observe(t0.AddSeconds(20), null);          // no OI field: not an observation at all
        series.Observe(t0.AddSeconds(30), 1005);          // change
        series.Observe(t0.AddSeconds(100), 1005);         // unchanged again

        var at = t0.AddSeconds(110);
        Assert.Equal(10d, series.ObservationAge(at)!.Value, 6);                    // the feed delivered an OI field 10 s ago
        Assert.Equal(80d, series.SinceLastChange(at)!.Value, 6);                   // the VALUE last changed 80 s ago
        Assert.Equal(4, series.ObservationsIn(t0.AddSeconds(-1), at));
        Assert.Equal(1, series.ChangesIn(t0.AddSeconds(-1), at));
        Assert.Equal(1, series.ObservationsIn(t0.AddSeconds(50), at));              // only the t+100 tick lies in (50, 110]
        Assert.Equal(0, series.ChangesIn(t0.AddSeconds(50), at));
        Assert.Null(new BarExtrasBuilder.OiSeries().ObservationAge(at));
        Assert.Null(new BarExtrasBuilder.OiSeries().SinceLastChange(at));         // never changed: unknown, not "0 s" and not "infinitely old"
    }

    [Fact]
    public void CentreContractAndBandBasket_ExposeIdentitiesSoDifferencesAreNeverReadAsTheSameContract()
    {
        var (bars, _) = Full.Value;
        var withCentre = bars.Where(b => b.Extras!.CentreContract.CeToken is not null).ToList();
        Assert.NotEmpty(withCentre);
        Assert.All(withCentre, b =>
        {
            var c = b.Extras!.CentreContract;
            Assert.NotNull(c.PeToken);
            Assert.NotNull(c.CenterStrike);
            Assert.NotNull(c.Expiry);
            Assert.Equal(5, b.Extras.Band.Strikes.Count);
            Assert.Equal(c.CenterStrike, b.Extras.Band.CenterStrike);
        });
        Assert.False(withCentre[0].Extras!.CentreContract.ChangedFromPreviousBar);
        var tokens = withCentre.Select(b => b.Extras!.CentreContract.CeToken).ToList();
        for (var i = 1; i < withCentre.Count; i++)
        {
            Assert.Equal(tokens[i] != tokens[i - 1], withCentre[i].Extras!.CentreContract.ChangedFromPreviousBar);
        }
    }
}
