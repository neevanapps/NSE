using System.Text.Json;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Tests.Trading.Adapters;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Core.Costs;
using NiftySignal.Trading.Core.Execution;
using NiftySignal.Trading.Core.Variants;
using NiftySignal.Trading.Research;
using Xunit.Abstractions;

namespace NiftySignal.Tests.Trading.Research;

/// <summary>
/// Independent checks of the metric inputs and an end-to-end run of the FROZEN matrix on the SYNTHETIC session. The synthetic data has no market
/// meaning: these tests prove that the machinery is causal, consistent and traceable, and say nothing about any edge.
/// </summary>
public class MetricAndRunTests(ITestOutputHelper output)
{
    private static readonly IReadOnlyList<SourceTick> Rows = SyntheticSession.Rows(new SyntheticSession.Options
    {
        Windows = new[] { (SyntheticSession.Ist(9, 15), SyntheticSession.Ist(11, 15)) },
    });

    private static readonly SessionFreeze Freeze = SyntheticSession.Freeze(Rows);

    private static List<(TranslatedBar Bar, IReadOnlyList<ExactAdaptiveBar> CompleteBars)> CollectBars()
    {
        var translator = new AdaptiveEventTranslator(Freeze, SyntheticSession.Translator(Freeze));
        var collected = new List<(TranslatedBar, IReadOnlyList<ExactAdaptiveBar>)>();
        void Collect(IReadOnlyList<TranslatedGroup> groups)
        {
            foreach (var g in groups)
            {
                foreach (var b in g.Bars)
                {
                    // The completed futures bars known when this bar completed (bars of later groups may already exist inside the translator, so slice by sequence).
                    collected.Add((b, translator.FutureBars.Where(x => x.IsComplete && x.BarSeq <= b.Event.BarSeq).OrderBy(x => x.BarSeq).ToList()));
                }
            }
        }

        foreach (var row in Rows)
        {
            translator.Offer(row);
            Collect(translator.Release());
        }

        Collect(translator.Finish());
        return collected;
    }

    private static readonly Lazy<List<(TranslatedBar Bar, IReadOnlyList<ExactAdaptiveBar> CompleteBars)>> Bars = new(CollectBars);

    [Fact]
    public void StraddleDirectionalAndCommonResidual_AreDistinctQuantities_ThatSatisfyTheirDefiningIdentities()
    {
        var checkedBars = 0;
        var straddleDiffersFromCommon = 0;
        foreach (var (bar, _) in Bars.Value)
        {
            var r = MetricExtractor.Residual(bar.Metrics);
            if (r is not { Available: true, CeBase: { } ceBase, PeBase: { } peBase })
            {
                continue;
            }

            // Straddle % = 100 x (CE residual + PE residual) / (CE base + PE base); CE residual = CE% x CE base / 100 (and likewise PE).
            var expectedStraddle = (r.CeResidualPct!.Value * ceBase + r.PeResidualPct!.Value * peBase) / (ceBase + peBase);
            Assert.Equal(expectedStraddle, r.StraddleResidualPct!.Value, 9);
            Assert.Equal(r.CeResidualPct.Value - r.PeResidualPct.Value, r.DirectionalResidualPct!.Value, 9);
            Assert.Equal((r.CeResidualPct.Value + r.PeResidualPct.Value) / 2d, r.CommonResidualPct!.Value, 9);
            if (Math.Abs(r.StraddleResidualPct.Value - r.CommonResidualPct.Value) > 1e-9)
            {
                straddleDiffersFromCommon++;
            }

            Assert.Equal(r.StraddleResidualPct.Value, MetricExtractor.Read(ResearchMetric.StraddleResidualPct, bar.Metrics)!.Value);
            Assert.Equal(r.DirectionalResidualPct.Value, MetricExtractor.Read(ResearchMetric.DirectionalResidualPct, bar.Metrics)!.Value);
            checkedBars++;
        }

        Assert.True(checkedBars > 20, $"only {checkedBars} bars had an available residual");
        Assert.True(straddleDiffersFromCommon > 0, "straddle and common residual must not be interchangeable");
    }

    [Fact]
    public void FuturesRollingReturnAndStrictRatio_MatchAnIndependentRecomputationFromTheLastTenCompletedBars()
    {
        var checkedBars = 0;
        foreach (var (bar, complete) in Bars.Value)
        {
            var read = MetricExtractor.Read(ResearchMetric.FuturesRollingReturnBps, bar.Metrics);
            var strict = MetricExtractor.Read(ResearchMetric.FuturesRollingStrictRatio, bar.Metrics);
            if (complete.Count < 10)
            {
                Assert.Null(read);
                Assert.Null(strict);
                continue;
            }

            var window = complete.TakeLast(10).ToList();
            var expectedReturn = (window[^1].Close - window[0].Open) / window[0].Open * 10_000d;
            var volume = window.Sum(b => b.Volume);
            var expectedStrict = volume > 0 ? (double)window.Sum(b => b.StrictBuyVolume - b.StrictSellVolume) / volume : 0d;
            Assert.Equal(expectedReturn, read!.Value, 9);
            Assert.Equal(expectedStrict, strict!.Value, 12);
            checkedBars++;
        }

        Assert.True(checkedBars > 20);
    }

    [Fact]
    public void TheRelativeRollingStrictRatio_IsTheCallSideMinusThePutSide_OfTheNotionalMeasurement()
    {
        var checkedBars = 0;
        foreach (var (bar, _) in Bars.Value)
        {
            var value = MetricExtractor.Read(ResearchMetric.RelativeRollingStrictRatio, bar.Metrics);
            var c = bar.Metrics.Call;
            var p = bar.Metrics.Put;
            if (c is { Available: true, NotionalRollingStrictDeltaRatioTotal: { } ce } && p is { Available: true, NotionalRollingStrictDeltaRatioTotal: { } pe })
            {
                Assert.Equal(ce - pe, value!.Value, 12);
                checkedBars++;
            }
            else
            {
                Assert.Null(value);
            }
        }

        output.WriteLine($"relative-ratio bars with both sides available: {checkedBars} of {Bars.Value.Count}");
    }

    [Fact]
    public void NoMetricIsReadFromABarThatHasNotCompleted_TheFeedIsFilledAtTheBarsOwnInstant()
    {
        var run = SyntheticSession.NewRun(Freeze);
        var feed = new BarMetricsFeed();
        var seenAt = new List<(long BarSeq, DateTimeOffset Now)>();
        run.BarObserver = b =>
        {
            feed.Add(b);
            seenAt.Add((b.Event.BarSeq, b.Event.AvailableAt));
            Assert.Null(feed.Get(b.Event.BarSeq + 1));
        };

        HistoricalAdapter.Run(run, Rows);

        Assert.NotEmpty(seenAt);
        Assert.Equal(seenAt.Select(s => s.BarSeq).Order(), seenAt.Select(s => s.BarSeq));
    }

    // ------------------------------------------------------------------ end to end on the synthetic session

    private static readonly Lazy<SessionRun> Matrix = new(() => SessionRunner.Run(Freeze, SyntheticSession.Translator(Freeze), Rows, ResearchMatrix.Frozen(), "synthetic"));

    [Fact]
    public void TheFrozenMatrix_RunsEndToEnd_EveryVariantIsReported_AndTheConfigurationIsAsPreRegistered()
    {
        var run = Matrix.Value;
        var result = run.Result;

        Assert.Equal(32, result.Variants.Count);
        Assert.Equal(ResearchMatrix.Frozen().Select(v => v.Id).Order(StringComparer.Ordinal), result.Variants.Select(v => v.VariantId).Order(StringComparer.Ordinal));
        Assert.Contains("TEST-ONLY", result.LiquidationConfiguration, StringComparison.Ordinal);
        Assert.Contains("15:10", result.LiquidationConfiguration, StringComparison.Ordinal);
        Assert.Contains("PROVISIONAL", result.CostConfiguration, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("HARNESS-TEST-ONLY:", result.ConfigVersion, StringComparison.Ordinal);
        Assert.Equal(Freeze.WeeklyOptionExpiry == Freeze.TradeDate, result.IsExpiryDay);
        output.WriteLine($"bars={result.Bars} valid={result.ValidBars} ready={result.ReadyBars} firstReady={result.FirstReadyBarEndIst}");
        foreach (var v in result.Variants.Where(v => v.TradesOpened > 0).Take(40))
        {
            output.WriteLine($"{v.VariantId}: opp={v.Opportunities} attempts={v.EntryAttempts} opened={v.TradesOpened} closed={v.ClosedTrades} unresolved={v.UnresolvedPositions} states={string.Join(",", v.SignalStateCounts.Select(s => s.Key + "=" + s.Value))}");
        }
    }

    [Fact]
    public void EveryTrade_HonoursTheEntryWindowThePremiumBandAndTheQuantity_AndNoOptionalExitEverFires()
    {
        var ist = TimeSpan.FromHours(5.5);
        var trades = Matrix.Value.Result.Variants.SelectMany(v => v.Trades.Select(t => (v.VariantId, Trade: t))).ToList();

        Assert.NotEmpty(trades);
        foreach (var (id, t) in trades)
        {
            var local = t.OpenedAtUtc.ToOffset(ist).TimeOfDay;
            Assert.True(local >= new TimeSpan(9, 30, 0) && local < new TimeSpan(15, 0, 0), $"{id} {t.PositionId} opened at {local}");
            Assert.InRange(t.AvgEntryPrice, 0m, 150m);          // an entry fill is at or below the qualifying ask, which the band caps at 150
            Assert.True(t.Quantity > 0 && t.Quantity % 65 == 0, $"{id} quantity {t.Quantity}");
            Assert.All(t.ExitReasons, reason => Assert.Contains(reason, new[] { "StrategyExit", "SessionLiquidation" }));
        }

        var summaryReasons = Matrix.Value.Result.Variants.SelectMany(v => v.ExitFillsByReason.Keys).Distinct().ToList();
        Assert.All(summaryReasons, r => Assert.Contains(r, new[] { "StrategyExit", "SessionLiquidation" }));
    }

    [Fact]
    public void ASignalExit_IsTraceableFromTheOppositeSignalToTheExitOrder()
    {
        var run = Matrix.Value;
        var withExit = run.Result.Variants.FirstOrDefault(v => v.ExitFillsByReason.ContainsKey("StrategyExit"));
        Assert.NotNull(withExit);

        var mine = run.Outputs.Where(o => o.VariantId == withExit!.VariantId).ToList();
        var exitOrders = mine.OfType<ExitOrderCreated>().Where(e => e.Reason == ExitReason.StrategyExit).ToList();
        var fills = mine.OfType<FillRecord>().Where(f => f.Reason == ExitReason.StrategyExit).ToList();

        Assert.NotEmpty(exitOrders);
        Assert.NotEmpty(fills);
        Assert.All(fills, f => Assert.Equal(TradeSide.Sell, f.Side));
        Assert.All(exitOrders, e => Assert.Contains(withExit!.Trades, t => t.PositionId == e.PositionId));
        output.WriteLine($"{withExit!.VariantId}: {exitOrders.Count} signal exit order(s), first at {exitOrders[0].At:O} for {exitOrders[0].PositionId}");
    }
    [Fact]
    public void TheSessionResult_IsDeterministic_AndSerialisesToStableJson()
    {
        var again = SessionRunner.Run(Freeze, SyntheticSession.Translator(Freeze), Rows, ResearchMatrix.Frozen(), "synthetic");

        Assert.Equal(JsonSerializer.Serialize(Matrix.Value.Result), JsonSerializer.Serialize(again.Result));
        Assert.Equal(Matrix.Value.MetricRows.Count, again.MetricRows.Count);
    }

    [Fact]
    public void TheAggregator_TotalsMatchThePerSessionNumbers_AndKeepsEveryVariant()
    {
        var session = Matrix.Value.Result;
        var twice = new[] { session, session with { TradeDate = "2099-01-01", IsExpiryDay = !session.IsExpiryDay } };

        var report = ResearchAggregator.Aggregate(twice, new[] { new Exclusion("2098-01-01", "no opening coverage") });

        Assert.Equal(32, report.Variants.Count);
        Assert.Equal(2, report.Sessions.Count);
        foreach (var a in report.Variants)
        {
            var one = session.Variants.Single(v => v.VariantId == a.VariantId);
            Assert.Equal(2 * one.ClosedNetPnl, a.Net);
            Assert.Equal(2 * one.TradesOpened, a.TradesOpened);
            Assert.Equal(one.ClosedNetPnl, a.ExpiryNet + a.NonExpiryNet - one.ClosedNetPnl);
        }

        var markdown = ReportWriter.Markdown(report, twice);
        Assert.Contains("Development data", markdown, StringComparison.Ordinal);
        Assert.Contains("no opening coverage", markdown, StringComparison.Ordinal);
        Assert.All(report.Variants, a => Assert.Contains(a.VariantId, markdown, StringComparison.Ordinal));
    }

    [Fact]
    public void Aggregation_Helpers_AreArithmeticallyCorrect()
    {
        Assert.Equal(0m, ResearchAggregator.MaxDrawdown(new[] { 1m, 2m, 3m }));
        Assert.Equal(7m, ResearchAggregator.MaxDrawdown(new[] { 5m, -3m, -4m, 6m, -1m }));        // peak 5, trough -2
        Assert.Equal(2.5, ResearchAggregator.Median(new[] { 1, 2, 3, 4 }));
        Assert.Equal(2d, ResearchAggregator.Median(new[] { 1, 2, 9 }));
        Assert.Equal(0d, ResearchAggregator.Median(Array.Empty<int>()));
    }
}
