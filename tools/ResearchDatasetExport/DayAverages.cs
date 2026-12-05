using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain.Enums;
using NiftySignal.Host;

namespace ResearchDatasetExport;

/// <summary>Row projections for the Dashboard DAY AVG / Residual AVG classes (field-for-field copies of the private Host mappers; the DAY AVG classes themselves are the Dashboard's).</summary>
public static class DayAverageRows
{
    public static AdaptiveRollingStateRow? Rolling(AdaptiveFlowState flow)
    {
        if (flow.Rolling is not { } s)
        {
            return null;
        }

        return new AdaptiveRollingStateRow
        {
            SessionId = 0,
            StartBarSeq = s.StartBarSeq,
            EndBarSeq = s.EndBarSeq,
            StartAvailableAtUtc = s.StartAvailableAtUtc,
            EndAvailableAtUtc = s.EndAvailableAtUtc,
            WindowBars = s.WindowBars,
            WindowVolume = s.WindowVolume,
            ElapsedSeconds = s.ElapsedSeconds,
            StartPrice = s.StartPrice,
            EndPrice = s.EndPrice,
            High = s.High,
            Low = s.Low,
            PriceDisplacement = s.PriceDisplacement,
            ReturnBps = s.ReturnBps,
            PathLength = s.PathLength,
            Efficiency = s.Efficiency,
            SignedEfficiency = s.SignedEfficiency,
            StrictBuyVolume = s.StrictBuyVolume,
            StrictSellVolume = s.StrictSellVolume,
            StrictUnknownVolume = s.StrictUnknownVolume,
            StrictDelta = s.StrictDelta,
            StrictQuoteCoverage = s.StrictQuoteCoverage,
            StrictDeltaRatioTotal = s.StrictDeltaRatioTotal,
            StrictDeltaRatioClassified = s.StrictDeltaRatioClassified,
            EnrichedBuyVolume = s.EnrichedBuyVolume,
            EnrichedSellVolume = s.EnrichedSellVolume,
            EnrichedUnknownVolume = s.EnrichedUnknownVolume,
            EnrichedDelta = s.EnrichedDelta,
            EnrichedDeltaRatio = s.EnrichedDeltaRatio,
            FallbackShare = s.FallbackShare,
            OiStart = s.OiStart,
            OiEnd = s.OiEnd,
            OiChange = s.OiChange,
            OiChangePct = s.OiChangePct,
            VolumePerSecond = s.VolumePerSecond,
            TradeUpdates = s.TradeUpdates,
            WindowRange = s.WindowRange,
            PriceDirection = s.PriceDirection,
            StrictDeltaDirection = s.StrictDeltaDirection,
            EnrichedDeltaDirection = s.EnrichedDeltaDirection,
            PriceStrictDeltaAgree = s.PriceStrictDeltaAgree,
            PriceEnrichedDeltaAgree = s.PriceEnrichedDeltaAgree,
            RollingStrictDeltaChange = flow.RollingStrictDeltaChange,
            RollingStrictAbsDeltaChange = flow.RollingStrictAbsDeltaChange,
            RollingEnrichedDeltaChange = flow.RollingEnrichedDeltaChange,
            RollingOiChangePctChange = flow.RollingOiChangePctChange,
            StrictDominanceEvolution = flow.StrictDominanceEvolution,
            IsStrong = flow.IsStrong,
            WeakeningSequence = flow.WeakeningSequence,
            StrongBaseBarSeq = flow.StrongBaseBarSeq,
            Weak1BarSeq = flow.Weak1BarSeq,
            State = flow.State,
        };
    }

    /// <summary>The persisted residual row (unavailable readings store 0 and IsAvailable = false, exactly like the Host row; the Dashboard classes filter on IsAvailable).</summary>
    public static AdaptiveOptionResidualBarRow Residual(int barSeq, DateTimeOffset endUtc, ResidualBarResult result, double? anchorCenter)
    {
        var r = result.Reading;
        return new AdaptiveOptionResidualBarRow
        {
            SessionId = 0,
            BarSeq = barSeq,
            Variant = result.Variant,
            EndAvailableAtUtc = endUtc,
            CenterStrike = r?.CenterStrike ?? anchorCenter ?? 0d,
            FutureChangeFrom0930 = r?.FutureChangeFrom0930 ?? 0d,
            ModeledWeeklyUnderlying = r?.ModeledWeeklyUnderlying ?? 0d,
            CEActual = r?.CEActual ?? 0d,
            CEExpected = r?.CEExpected ?? 0d,
            CEActualChange = r?.CEActualChange ?? 0d,
            CEExpectedChange = r?.CEExpectedChange ?? 0d,
            CEResidual = r?.CEResidual ?? 0d,
            CEResidualPct = r?.CEResidualPct ?? 0d,
            PEActual = r?.PEActual ?? 0d,
            PEExpected = r?.PEExpected ?? 0d,
            PEActualChange = r?.PEActualChange ?? 0d,
            PEExpectedChange = r?.PEExpectedChange ?? 0d,
            PEResidual = r?.PEResidual ?? 0d,
            PEResidualPct = r?.PEResidualPct ?? 0d,
            DirectionalResidualPct = r?.DirectionalResidualPct ?? 0d,
            ResidualDelta = result.ResidualDelta,
            ResidualDirection = result.ResidualDirection,
            FuturesRollingDirection = result.FuturesRollingDirection,
            Relationship = result.Relationship,
            CommonResidualPct = r?.CommonResidualPct ?? 0d,
            MaxQuoteAgeSeconds = r?.MaxQuoteAgeSeconds ?? 0d,
            IsAvailable = result.IsAvailable,
            UnavailableReason = result.UnavailableReason,
        };
    }

    public static List<AdaptiveResidualAnchorComponentRow> Anchors(OptionResidualAnchor? anchor) =>
        anchor is null
            ? []
            : anchor.Calls.Concat(anchor.Puts).Select(c => new AdaptiveResidualAnchorComponentRow
            {
                SessionId = 0, Side = c.Instrument.OptionType, Strike = c.Instrument.Strike, Token = c.Instrument.Token, TradingSymbol = c.Instrument.TradingSymbol, LotSize = c.Instrument.LotSize,
                IsCenterStrike = c.IsCenterStrike, Price0930 = c.Price0930, ImpliedVolatility0930 = c.ImpliedVolatility0930, QuoteTimestampUtc = c.QuoteTimestampUtc, QuoteAgeSeconds = c.QuoteAgeSeconds,
            }).ToList();
}

/// <summary>The expanding DAY AVG of the Dashboard (all completed bars from the session start through the bar), computed by the Dashboard's own aggregation classes.</summary>
public sealed record DayAvgBar(FuturesAvgRow Futures, ResidualAverage ResidualAtm, ResidualAverage ResidualBand);

public static class DayAverageCompute
{
    public static List<DayAvgBar> Build(Collected col)
    {
        var grid = col.Bars.Select(b => new AdaptiveFuturesGridRow(Rows.Future(b.Pkg.FutureBar), DayAverageRows.Rolling(b.Pkg.FlowState))).ToList();
        var micro = col.Bars.Select(b => Rows.Micro(b.Pkg.FutureBar.BarSeq, b.Pkg.Microstructure)).ToList();
        var basis = col.Bars.Select(b => b.Pkg.Basis is null ? null : AdaptiveSupplementalPersistence.MapBasis(0, b.Pkg.FutureBar.BarSeq, b.Pkg.Basis)).ToList();
        var anchors = DayAverageRows.Anchors(col.Freeze.ResidualAnchor);
        var anchorCentre = col.Freeze.ResidualAnchor?.CenterStrike;
        var residuals = new List<AdaptiveOptionResidualBarRow>();
        var result = new List<DayAvgBar>(col.Bars.Count);
        for (var k = 0; k < col.Bars.Count; k++)
        {
            var p = col.Bars[k].Pkg;
            residuals.AddRange(p.Residuals.Select(x => DayAverageRows.Residual(p.FutureBar.BarSeq, p.FutureBar.EndAvailableAtUtc, x, anchorCentre)));
            var upto = grid.Take(k + 1).ToList();
            var avg = FuturesAverages.Compute(upto, seq => micro[seq - 1], seq => basis[seq - 1]);
            result.Add(new DayAvgBar(
                avg,
                ResidualAverages.Compute(residuals, ResidualVariant.Atm, anchors, p.FutureBar.BarSeq),
                ResidualAverages.Compute(residuals, ResidualVariant.AtmPlusMinus2, anchors, p.FutureBar.BarSeq)));
        }

        return result;
    }
}
