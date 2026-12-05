using NiftySignal.MarketState;
using NiftySignal.MarketSummary;
using Xunit;

namespace NiftySignal.Tests.MarketState;

public class WindowInputTests
{
    private static void Same(Metric prod, RawMetric mine, string what)
    {
        Assert.True(Eq(prod.Raw, mine.Raw), $"{what} raw {prod.Raw} vs {mine.Raw}");
        Assert.True(Eq(prod.Num, mine.Num), $"{what} num {prod.Num} vs {mine.Num}");
        Assert.True(Eq(prod.Den, mine.Den), $"{what} den {prod.Den} vs {mine.Den}");
    }
    private static bool Eq(double? a, double? b) => a is null ? b is null : b is not null && Math.Abs(a.Value - b.Value) <= 1e-9 * Math.Max(1, Math.Abs(a.Value));

    /// <summary>The nine inputs from the renumbered-window method equal the production 5 and 10 bar rows (metric by metric), over many end bars.</summary>
    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    public void Renumbered_window_equals_the_native_production_row(int n)
    {
        var src = Synth.Build(40);
        for (var end = n + 3; end <= 40; end++)
        {
            var basket = BasketResolver.Resolve(Synth.Expiry, Synth.Centre, src.Listed, 0);
            var fw = FuturesSummaryCalculator.Compute(src.Futures.ToDictionary(x => x.Key, x => x.Value), end).First(r => r.Window.Bars == n);
            var fd = DepthSummaryCalculator.Futures(src.FuturesDepth.ToDictionary(x => x.Key, x => x.Value), end).First(r => r.Window.Bars == n);
            var ow = OptionSummaryCalculator.Compute(basket, GridKind.Total, src.History, end).Rows.First(r => r.Window.Bars == n);
            var dw = DepthSummaryCalculator.Direction(basket, GridKind.Total, src.DepthHistory, end).First(r => r.Window.Bars == n);
            var gr = GreekChangeCalculator.Compute(basket.Contracts, src.History, end - n + 1, end);
            var mine = WindowInputCalculator.Compute(src, end, n, Synth.Centre, Synth.Expiry);
            Same(fw.Price, mine.Metrics["f_price"], $"f_price {n}/{end}");
            Same(fw.Enriched, mine.Metrics["f_enriched"], $"f_enriched {n}/{end}");
            Same(fd.Ofi5, mine.Metrics["f_ofi5"], $"f_ofi5 {n}/{end}");
            Same(fd.MicroDev5, mine.Metrics["f_md5"], $"f_md5 {n}/{end}");
            Same(gr.Delta.Direction, mine.Metrics["o_greek"], $"o_greek {n}/{end}");
            Same(ow.Direction!.Enriched, mine.Metrics["o_enriched"], $"o_enriched {n}/{end}");
            Same(ow.Direction!.Activity, mine.Metrics["o_activity"], $"o_activity {n}/{end}");
            Same(dw.Ofi5Dir, mine.Metrics["o_ofi5"], $"o_ofi5 {n}/{end}");
            Same(dw.MicroDev5Dir, mine.Metrics["o_md5"], $"o_md5 {n}/{end}");
            Assert.All(Methodology.Metrics, m => Assert.Null(mine.Unavailable[m]));
        }
    }

    /// <summary>20 bars has no production row. Additive families (net/gross sums) must equal the sum of the two 10-bar halves; this is the independent cross-check of the 20-bar method.</summary>
    [Fact]
    public void Twenty_bar_additive_numerators_and_denominators_equal_the_sum_of_two_ten_bar_halves()
    {
        var src = Synth.Build(60);
        foreach (var end in new[] { 20, 33, 47, 60 })
        {
            var w20 = WindowInputCalculator.Compute(src, end, 20, Synth.Centre, Synth.Expiry);
            var a = WindowInputCalculator.Compute(src, end, 10, Synth.Centre, Synth.Expiry);
            var b = WindowInputCalculator.Compute(src, end - 10, 10, Synth.Centre, Synth.Expiry);
            foreach (var m in new[] { "f_enriched", "f_ofi5", "o_enriched", "o_ofi5" })
            {
                Assert.Equal(a.Metrics[m].Num!.Value + b.Metrics[m].Num!.Value, w20.Metrics[m].Num!.Value, 9);
                Assert.Equal(a.Metrics[m].Den!.Value + b.Metrics[m].Den!.Value, w20.Metrics[m].Den!.Value, 9);
            }
            Assert.All(Methodology.Metrics, m => Assert.Null(w20.Unavailable[m]));
        }
    }

    [Fact]
    public void Options_enriched_matches_an_independent_sum_over_contract_rows_for_5_10_and_20_bars()
    {
        var src = Synth.Build(40);
        foreach (var n in new[] { 5, 10, 20 })
        {
            var end = 38; double dCe = 0, dPe = 0, tCe = 0, tPe = 0;
            foreach (var k in Synth.Strikes)
                for (var i = end - n + 1; i <= end; i++)
                {
                    var c = src.History.Get(Synth.Ce(k), i)!; var p = src.History.Get(Synth.Pe(k), i)!;
                    dCe += c.EnrichedDelta; tCe += c.EnrichedBuy + c.EnrichedSell + c.EnrichedUnknown;
                    dPe += p.EnrichedDelta; tPe += p.EnrichedBuy + p.EnrichedSell + p.EnrichedUnknown;
                }
            var m = WindowInputCalculator.Compute(src, end, n, Synth.Centre, Synth.Expiry).Metrics["o_enriched"];
            Assert.Equal(dCe - dPe, m.Num!.Value, 9); Assert.Equal(tCe + tPe, m.Den!.Value, 9); Assert.Equal(dCe - dPe, m.Raw!.Value, 9);
        }
    }

    [Fact]
    public void A_missing_contract_row_makes_flow_metrics_unavailable_and_nothing_is_substituted()
    {
        var src = Synth.Build(30, dropContractRow: (bar, tok) => bar == 27 && tok == Synth.Ce(24300));
        var w = WindowInputCalculator.Compute(src, 30, 5, Synth.Centre, Synth.Expiry);
        Assert.NotNull(w.Unavailable["o_enriched"]); Assert.NotNull(w.Unavailable["o_activity"]);
        Assert.Null(w.Unavailable["f_price"]);
        var later = WindowInputCalculator.Compute(src, 33 > 30 ? 30 : 30, 20, Synth.Centre, Synth.Expiry);
        Assert.NotNull(later.Unavailable["o_enriched"]);                                 // the 20-bar window also contains bar 27
        Assert.Null(WindowInputCalculator.Compute(src, 26, 5, Synth.Centre, Synth.Expiry).Unavailable["o_enriched"]);
    }

    [Fact]
    public void Dropping_a_row_changes_nothing_else_in_the_synthetic_session()
    {
        var a = Synth.Build(30); var b = Synth.Build(30, dropContractRow: (bar, tok) => bar == 12 && tok == Synth.Ce(24200));
        foreach (var tok in new[] { Synth.Ce(24100), Synth.Pe(24300) }) for (var i = 1; i <= 30; i++) Assert.Equal(a.History.Get(tok, i), b.History.Get(tok, i));
        Assert.Null(b.History.Get(Synth.Ce(24200), 12)); Assert.Equal(a.History.Get(Synth.Ce(24200), 13), b.History.Get(Synth.Ce(24200), 13));
    }

    [Fact]
    public void Missing_futures_depth_bar_makes_only_the_depth_metrics_unavailable()
    {
        var src = Synth.Build(30, dropFuturesDepth: b => b == 28);
        var w = WindowInputCalculator.Compute(src, 30, 5, Synth.Centre, Synth.Expiry);
        Assert.NotNull(w.Unavailable["f_ofi5"]); Assert.NotNull(w.Unavailable["f_md5"]);
        Assert.Null(w.Unavailable["f_price"]); Assert.Null(w.Unavailable["f_enriched"]);
    }

    [Fact]
    public void No_centre_or_no_expiry_fails_closed_for_every_options_metric()
    {
        var src = Synth.Build(30);
        var noCentre = WindowInputCalculator.Compute(src, 30, 5, null, Synth.Expiry);
        var noExpiry = WindowInputCalculator.Compute(src, 30, 5, Synth.Centre, null);
        foreach (var w in new[] { noCentre, noExpiry }) Assert.All(Methodology.OptionsMetrics, m => Assert.NotNull(w.Unavailable[m]));
        Assert.Null(noCentre.Unavailable["f_price"]);
    }

    [Fact]
    public void Basket_that_is_not_fully_listed_is_rejected_rather_than_filled()
    {
        var src = Synth.Build(30) with { Listed = Synth.Listed.Take(3).ToList() };       // ladder edge: ATM+2 not listed
        var w = WindowInputCalculator.Compute(src, 30, 5, Synth.Centre, Synth.Expiry);
        Assert.All(Methodology.OptionsMetrics, m => Assert.Equal(Reasons.BasketIncomplete, w.Unavailable[m]));
        Assert.NotEmpty(w.BasketProblems);
    }

    [Fact]
    public void Window_before_enough_bars_exist_is_unavailable()
    {
        var src = Synth.Build(30);
        var w = WindowInputCalculator.Compute(src, 10, 20, Synth.Centre, Synth.Expiry);
        Assert.All(Methodology.FuturesMetrics, m => Assert.NotNull(w.Unavailable[m]));
    }
}
