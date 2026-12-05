using System.Globalization;
using NiftySignal.AdaptiveObserver;
using NiftySignal.MarketSummary;
using NiftySignal.Tests.Trading.Adapters;
using ResearchDatasetExport;

namespace NiftySignal.Tests.Research;

/// <summary>
/// Dataset v3 rolling windows. The production windows (5 and 10 bars) are recomputed here DIRECTLY from the full history with the production calculators; the exporter's renumbered-window rows for
/// N = 5 and 10 must equal them. That is the same acceptance check the Level-5 forward-prep dataset tool applies. Synthetic session only; no outcomes, no weights.
/// </summary>
public sealed class RollingWindowParityTests
{
    static RollingWindowParityTests()
    {
        var manifest = Path.Combine(Path.GetTempPath(), "research-manifest-rw-test-" + Environment.ProcessId + ".json");
        File.WriteAllText(manifest, SessionRegistryTests.Manifest("2026-09-22"));
        Environment.SetEnvironmentVariable(ResearchSessionRegistry.EnvVar, manifest);
    }

    static readonly Lazy<(Collected Col, ExportResult Result)> Run = new(() =>
    {
        var freeze = new SessionFreeze
        {
            TradeDate = SyntheticSession.Day,
            Definition = new AdaptiveSessionDefinition(SyntheticSession.Day, SyntheticSession.Future, SyntheticSession.Future, SyntheticSession.Day.AddDays(7), 65, AdaptiveFixedClockV1.BarVolume, AdaptiveFixedClockV1.RollingWindowBars),
            WeeklyOptionExpiry = SyntheticSession.Expiry, Options = SyntheticSession.Chain(), OpenUtc = SyntheticSession.Ist(9, 15), SignalStartUtc = SyntheticSession.Ist(9, 30), SpotToken = "26000",
        };
        var col = Replay.Run(freeze, ResearchDatasetExportTests.Synthetic(SyntheticSession.Ist(9, 15), SyntheticSession.Ist(11, 0)));
        return (col, Exporter.Build(col));
    });

    static double? D(string text) => text.Length == 0 ? null : double.Parse(text, CultureInfo.InvariantCulture);

    [Fact]
    public void EveryBarHasAllFiveWindows_WithCompletenessFlags_AndIneligibleWindowsAreEmpty()
    {
        var t = Run.Value.Result.Rolling;
        var ix = t.Header.ToList();
        var bars = Run.Value.Result.Contexts.Count;
        Assert.Equal(bars * RollingWindows.Windows.Length, t.Rows.Count);
        Assert.Equal([1, 3, 5, 10, 20], RollingWindows.Windows);
        foreach (var row in t.Rows)
        {
            var complete = row[ix.IndexOf("window_complete")] == "true";
            var eligible = row[ix.IndexOf("window_eligible")] == "true";
            if (int.Parse(row[ix.IndexOf("bar_seq")]) < int.Parse(row[ix.IndexOf("window_bars")]))
            {
                Assert.False(complete);                                  // a window never spans bars that do not exist: no compression, no padding
            }

            if (!eligible)
            {
                Assert.All(new[] { "fut_price_dir_raw", "fut_ofi5_raw", "opt_greek_delta_dir_raw", "opt_depth_l5_dir_raw" }, c => Assert.Equal(string.Empty, row[ix.IndexOf(c)]));
                Assert.NotEqual(string.Empty, row[ix.IndexOf("window_ineligible_reason")]);
            }
        }

        Assert.Contains(t.Rows, r => r[ix.IndexOf("window_eligible")] == "true");
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    public void FuturesWindows_EqualTheProductionRowsComputedOnTheFullHistory(int window)
    {
        var (col, result) = Run.Value;
        var inp = RollingWindows.Inputs(col, result.Contexts);
        var t = result.Rolling;
        var ix = t.Header.ToList();
        var compared = 0;
        foreach (var row in t.Rows.Where(r => r[ix.IndexOf("window_bars")] == window.ToString() && r[ix.IndexOf("window_eligible")] == "true"))
        {
            var end = int.Parse(row[ix.IndexOf("bar_seq")]);
            var prod = FuturesSummaryCalculator.Compute(inp.Futures, end).Single(x => x.Window.Bars == window);
            var depth = DepthSummaryCalculator.Futures(inp.FuturesDepth, end).Single(x => x.Window.Bars == window);
            void Same(string column, Metric m)
            {
                Assert.Equal(m.Raw is null, row[ix.IndexOf(column + "_raw")].Length == 0);
                if (m.Raw is { } r)
                {
                    Assert.Equal(r, D(row[ix.IndexOf(column + "_raw")])!.Value, 9);
                }
            }

            Same("fut_price_dir", prod.Price);
            Same("fut_strict_dir", prod.Strict);
            Same("fut_enriched_dir", prod.Enriched);
            Same("fut_ofi_l1", prod.Ofi);
            Same("fut_microdev_l1", prod.MicroDev);
            Same("fut_ofi5", depth.Ofi5);
            Same("fut_microdev5", depth.MicroDev5);
            Same("fut_depth_l5", depth.Imbalance);
            compared++;
        }

        Assert.True(compared > 0, $"no eligible {window}-bar window in the synthetic session");
    }

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    public void OptionTotalWindows_EqualTheProductionRowsComputedOnTheFullHistory(int window)
    {
        var (col, result) = Run.Value;
        var inp = RollingWindows.Inputs(col, result.Contexts);
        var t = result.Rolling;
        var ix = t.Header.ToList();
        var compared = 0;
        foreach (var row in t.Rows.Where(r => r[ix.IndexOf("window_bars")] == window.ToString() && r[ix.IndexOf("window_eligible")] == "true" && r[ix.IndexOf("band_center_strike")].Length > 0))
        {
            var end = int.Parse(row[ix.IndexOf("bar_seq")]);
            var basket = BasketResolver.Resolve(DateOnly.Parse(row[ix.IndexOf("expiry")]), D(row[ix.IndexOf("band_center_strike")])!.Value, inp.Listed, 0);
            var prod = OptionSummaryCalculator.Compute(basket, GridKind.Total, inp.History, end).Rows.Single(x => x.Window.Bars == window);
            var depth = DepthSummaryCalculator.Direction(basket, GridKind.Total, inp.DepthHistory, end).Single(x => x.Window.Bars == window);
            void Same(string column, Metric? m)
            {
                Assert.Equal(m?.Raw is null, row[ix.IndexOf(column + "_raw")].Length == 0);
                if (m?.Raw is { } r)
                {
                    Assert.Equal(r, D(row[ix.IndexOf(column + "_raw")])!.Value, 9);
                }
            }

            Same("opt_strict_dir", prod.Direction?.Strict);
            Same("opt_enriched_dir", prod.Direction?.Enriched);
            Same("opt_ofi_l1_dir", prod.Direction?.Ofi);
            Same("opt_microdev_l1_dir", prod.Direction?.MicroDev);
            Same("opt_activity_dir", prod.Direction?.Activity);
            Same("opt_ofi5_dir", depth.Ofi5Dir);
            Same("opt_microdev5_dir", depth.MicroDev5Dir);
            Same("opt_depth_l5_dir", depth.Direction);
            Same("opt_greek_delta_dir", prod.Greeks?.Delta.Direction);
            compared++;
        }

        Assert.True(compared > 0, $"no eligible {window}-bar option window with a band centre in the synthetic session");
    }
}
