using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Services;
using NiftySignal.Host;

namespace ResearchDatasetExport;

/// <summary>
/// The persisted-row projections the production Dashboard classes read. The mapping code is the production code where it is public (<see cref="AdaptiveSupplementalPersistence"/>); the futures-bar mapping is a
/// field-for-field copy of the private <c>AdaptiveObserverPersistence.MapFuture</c> (a test pins the copy to the Dashboard-visible values).
/// </summary>
public static class Rows
{
    public static AdaptiveFutureBarRow Future(ExactAdaptiveBar b) => new()
    {
        SessionId = 0,
        BarSeq = b.BarSeq,
        StartAvailableAtUtc = b.StartAvailableAtUtc,
        EndAvailableAtUtc = b.EndAvailableAtUtc,
        FirstSourceTickId = b.FirstSourceTickId,
        LastSourceTickId = b.LastSourceTickId,
        DurationSeconds = b.DurationSeconds,
        Open = b.Open,
        High = b.High,
        Low = b.Low,
        Close = b.Close,
        BarPriceDisplacement = b.BarPriceDisplacement,
        Vwap = b.Vwap,
        Volume = b.Volume,
        TradeUpdates = b.TradeUpdates,
        StrictBuyVolume = b.StrictBuyVolume,
        StrictSellVolume = b.StrictSellVolume,
        StrictUnknownVolume = b.StrictUnknownVolume,
        StrictDelta = b.StrictDelta,
        StrictDeltaRatioTotal = b.StrictDeltaRatioTotal,
        StrictCoverage = b.StrictCoverage,
        EnrichedBuyVolume = b.EnrichedBuyVolume,
        EnrichedSellVolume = b.EnrichedSellVolume,
        EnrichedUnknownVolume = b.EnrichedUnknownVolume,
        EnrichedDelta = b.EnrichedDelta,
        EnrichedDeltaRatio = b.EnrichedDeltaRatio,
        OiOpen = b.OiOpen,
        OiClose = b.OiClose,
        OiChange = b.OiChange,
        Bid = b.Bid,
        Ask = b.Ask,
        BidQty = b.BidQty,
        AskQty = b.AskQty,
        Spread = b.Spread,
        BookImbalance = b.BookImbalance,
        Microprice = b.Microprice,
    };

    public static AdaptiveFuturesSupplementalRow? Micro(int barSeq, FuturesMicrostructureBar? m) => m is null ? null : AdaptiveSupplementalPersistence.MapFutures(0, barSeq, m);

    public static AdaptiveOptionStrikeBarRow Strike(int barSeq, DateTimeOffset end, OptionStrikeBarMetrics m) => AdaptiveSupplementalPersistence.MapStrike(0, barSeq, end, m);

    /// <summary>The futures ratio cells exactly as the Dashboard shows them (<see cref="FuturesRatios.Build"/>).</summary>
    public static FuturesRatioRow FuturesRatio(AdaptiveCompletedBarPackage p) => FuturesRatios.Build(Future(p.FutureBar), Micro(p.FutureBar.BarSeq, p.Microstructure));
}

/// <summary>Per-bar derived-new facts that do not come from the engine package (computed once, strictly from data available at the bar's end).</summary>
public sealed record BarExtras(FuturesRatioRow Ratios, FuturesDepthBar Depth, VixBar Vix, DayAvgBar DayAvg);

public static class Extras
{
    public static List<BarExtras> Build(Collected col)
    {
        var futureRows = col.RawByToken.GetValueOrDefault(col.Freeze.FutureToken) ?? [];
        var dayAvg = DayAverageCompute.Build(col);
        return col.Bars.Select((b, i) => new BarExtras(
            Rows.FuturesRatio(b.Pkg),
            FuturesDepth.Compute(futureRows, b.Pkg.FutureBar),
            VixBar.Compute(col.Vix, b.Pkg.FutureBar.StartAvailableAtUtc, b.Pkg.FutureBar.EndAvailableAtUtc),
            dayAvg[i])).ToList();
    }
}
