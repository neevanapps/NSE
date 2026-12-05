using NiftySignal.AdaptiveObserver;

namespace NiftySignal.Trading.Adapters;

// Fields the existing observer pipeline ALREADY computes for every completed bar but the original export did not carry (input contract V2). Nothing here is a new
// formula: values are copied from ExactAdaptiveBar, AdaptiveRollingState, FuturesMicrostructureBar, OptionsSupplementalBar and the option band results of the
// same AdaptiveCompletedBarPackage, plus three small bookkeeping trackers (open-interest observation ages, the futures trade-update tape for session extremes
// and the opening range). Every value is available at the bar's own availability instant; nullable means "not available", never zero.

/// <summary>Current-bar futures flow (strict and enriched), coverage and urgency.</summary>
public sealed record BarFlowExtras(
    double? Vwap,
    int TradeUpdates,
    long StrictBuy,
    long StrictSell,
    long StrictUnknown,
    long EnrichedBuy,
    long EnrichedSell,
    long EnrichedUnknown,
    double StrictCoverage,
    double EnrichedDeltaRatio,
    double FallbackShare,
    double DurationSeconds,
    double? VolumePerSecond);

/// <summary>Rolling (last 10 complete bars) futures statistics of <see cref="AdaptiveRollingState"/>; null on the bar when fewer than 10 complete bars exist.</summary>
public sealed record RollingExtras(
    int WindowBars,
    double ElapsedSeconds,
    double? VolumePerSecond,
    double StrictCoverage,
    double? StrictRatioClassified,
    double EnrichedDeltaRatio,
    double FallbackShare,
    double Efficiency,
    double SignedEfficiency,
    double PathLength,
    double WindowRange,
    double PriceDisplacement,
    int TradeUpdates,
    long? OiChange,
    double? OiChangePct);

/// <summary>
/// Futures open interest at the bar. <see cref="ObservationAgeSeconds"/> is the age of the latest tick that carried an OI field (feed recency);
/// <see cref="SecondsSinceLastChange"/> is how long the VALUE has been unchanged. They are different facts: an unchanged value says nothing about freshness.
/// </summary>
public sealed record FuturesOiExtras(
    long? OiOpen,
    long? OiClose,
    long? OiChange,
    int ObservationsInBar,
    int ChangesInBar,
    double? ObservationAgeSeconds,
    double? SecondsSinceLastChange);

public sealed record MicrostructureExtras(
    long? Ofi,
    int OfiTransitions,
    double? TobEnd,
    double? TobTimeWeighted,
    double? MicroDevEnd,
    double? MicroDevTimeWeighted,
    double ValidBookSeconds,
    double InvalidBookSeconds,
    double TobUsableSeconds,
    int BookStateChanges);

/// <summary>
/// The centre CE/PE contracts frozen for the bar by the existing ATMÂ±2 band selection (a basket that can roll every bar), their open-interest observations and
/// the price/OI position heuristics. The heuristics are behaviour-compatible labels from OI change and mid change; they do not identify participants.
/// </summary>
public sealed record CentreContractExtras(
    string? CeToken,
    string? PeToken,
    double? CenterStrike,
    string? Expiry,
    bool ChangedFromPreviousBar,
    long? CeOiStart,
    long? CeOiEnd,
    long? CeOiDelta,
    long? PeOiStart,
    long? PeOiEnd,
    long? PeOiDelta,
    double? CeOiObservationAgeSeconds,
    double? CeOiSecondsSinceChange,
    double? PeOiObservationAgeSeconds,
    double? PeOiSecondsSinceChange,
    double? CeMidDelta,
    double? PeMidDelta,
    string? CePosition,
    string? PePosition,
    long? CeOfi,
    long? PeOfi,
    string? UnavailableReason);

/// <summary>The re-centred option flow band of the bar (5 strikes around the synthetic ATM) and its rolling open-interest change.</summary>
public sealed record BandBasketExtras(
    double? CenterStrike,
    IReadOnlyList<double> Strikes,
    bool Recentred,
    double? PreviousCenterStrike,
    long? CallRollingOiChange,
    double? CallRollingOiChangePct,
    long? PutRollingOiChange,
    double? PutRollingOiChangePct);

/// <summary>An extreme of the futures trade-price tape: the price, the availability instant of the first trade update that printed it and the completed bar containing that instant.</summary>
public sealed record PriceExtreme(double Price, DateTimeOffset At, int? BarSeq);

public sealed record OpeningRangeExtras(
    PriceExtreme? High,
    PriceExtreme? Low,
    DateTimeOffset From,
    DateTimeOffset To,
    bool Complete,
    int TradeUpdates);

/// <summary>Session open/high/low AS OF the bar's end (completed bars only) plus the 09:15-09:30 opening range resolved on the trade-update tape, not on bar OHLC.</summary>
public sealed record SessionExtras(
    double? Open,
    int? OpenBarSeq,
    PriceExtreme? High,
    PriceExtreme? Low,
    OpeningRangeExtras OpeningRange,
    bool BarSpansSignalStart);

public sealed record BarExtras(
    BarFlowExtras Flow,
    RollingExtras? Rolling,
    FuturesOiExtras FuturesOi,
    MicrostructureExtras? Microstructure,
    CentreContractExtras CentreContract,
    BandBasketExtras Band,
    SessionExtras Session,
    string AdaptiveState);

/// <summary>
/// Builds <see cref="BarExtras"/> inside the translator, fed by the SAME released ticks in the SAME order as the observer engine, so every value is causal:
/// it only sees groups up to the bar's own availability instant. Holds the futures trade-update tape (second enricher instance: the existing calculator),
/// per-token open-interest observation series and the previous bar's centre contract / band centre.
/// </summary>
public sealed class BarExtrasBuilder
{
    /// <summary>Per-token open-interest observation series (public for tests): when the feed last delivered an OI field and when the VALUE last changed are tracked separately.</summary>
    public sealed class OiSeries
    {
        public List<long> ObservationTicks { get; } = new();
        public List<long> ChangeTicks { get; } = new();
        public long? LastValue { get; private set; }

        public void Observe(DateTimeOffset at, long? oi)
        {
            if (oi is null)
            {
                return;
            }

            ObservationTicks.Add(at.UtcTicks);
            if (LastValue is { } previous && previous != oi.Value)
            {
                ChangeTicks.Add(at.UtcTicks);
            }

            LastValue = oi;
        }

        public int ObservationsIn(DateTimeOffset after, DateTimeOffset through) => CountIn(ObservationTicks, after, through);

        public int ChangesIn(DateTimeOffset after, DateTimeOffset through) => CountIn(ChangeTicks, after, through);

        public double? ObservationAge(DateTimeOffset at) => AgeSeconds(ObservationTicks, at);

        public double? SinceLastChange(DateTimeOffset at) => ChangeTicks.Count == 0 ? null : AgeSeconds(ChangeTicks, at);

        public int CountIn(List<long> ticks, DateTimeOffset after, DateTimeOffset through)
            => UpperBound(ticks, through.UtcTicks) - UpperBound(ticks, after.UtcTicks);

        public double? AgeSeconds(List<long> ticks, DateTimeOffset at)
        {
            var i = UpperBound(ticks, at.UtcTicks);
            return i == 0 ? null : (at.UtcTicks - ticks[i - 1]) / (double)TimeSpan.TicksPerSecond;
        }

        // First index whose value is strictly greater than the probe.
        private static int UpperBound(List<long> ticks, long probe)
        {
            int lo = 0, hi = ticks.Count;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) / 2);
                if (ticks[mid] <= probe)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }
    }

    private readonly SessionFreeze _freeze;
    private readonly AdaptiveTradeFlowEnricher _enricher = new();
    private readonly Dictionary<string, OiSeries> _oi = new(StringComparer.Ordinal);
    private readonly List<(long Ticks, double Price)> _tape = new();
    private PriceExtreme? _orHigh;
    private PriceExtreme? _orLow;
    private int _orUpdates;
    private DateTimeOffset _latestFutureTickAt = DateTimeOffset.MinValue;
    private double? _sessionHigh;
    private int _sessionHighBar;
    private double? _sessionLow;
    private int _sessionLowBar;
    private string? _previousCeToken;
    private double? _previousBandCenter;

    public BarExtrasBuilder(SessionFreeze freeze) => _freeze = freeze;

    /// <summary>Feeds one released availability group: every row's open-interest observation and, in id order, the futures trade-update tape.</summary>
    public void ObserveGroup(IEnumerable<(string Token, CleanObserverTick Tick)> rows)
    {
        var list = rows.ToList();
        foreach (var (token, tick) in list)
        {
            if (!_oi.TryGetValue(token, out var series))
            {
                _oi[token] = series = new OiSeries();
            }

            series.Observe(tick.AvailableAt, tick.OpenInterest);
        }

        foreach (var (_, tick) in list.Where(r => r.Token == _freeze.FutureToken).OrderBy(r => r.Tick.Id))
        {
            var e = _enricher.Process(tick);
            _latestFutureTickAt = tick.AvailableAt;
            if (e.TradeVolume > 0)
            {
                _tape.Add((tick.AvailableAt.UtcTicks, tick.Last));
                ObserveOpeningRange(tick.AvailableAt, tick.Last);
            }
        }
    }

    private void ObserveOpeningRange(DateTimeOffset at, double price)
    {
        if (at < _freeze.ObservationStartUtc || at >= _freeze.SignalStartUtc)
        {
            return;
        }

        _orUpdates++;
        if (_orHigh is null || price > _orHigh.Price)
        {
            _orHigh = new PriceExtreme(price, at, null);
        }

        if (_orLow is null || price < _orLow.Price)
        {
            _orLow = new PriceExtreme(price, at, null);
        }
    }

    public BarExtras Build(AdaptiveCompletedBarPackage package, IReadOnlyList<ExactAdaptiveBar> allBars)
    {
        var bar = package.FutureBar;
        var bars = allBars.Where(b => b.IsComplete && b.BarSeq <= bar.BarSeq).OrderBy(b => b.BarSeq).ToList();
        var duration = bar.DurationSeconds;
        var flow = new BarFlowExtras(
            bar.Vwap,
            bar.TradeUpdates,
            bar.StrictBuyVolume,
            bar.StrictSellVolume,
            bar.StrictUnknownVolume,
            bar.EnrichedBuyVolume,
            bar.EnrichedSellVolume,
            bar.EnrichedUnknownVolume,
            bar.StrictCoverage,
            bar.EnrichedDeltaRatio,
            bar.Volume > 0 ? (double)(bar.StrictUnknownVolume - bar.EnrichedUnknownVolume) / bar.Volume : 0d,
            duration,
            duration > 0d ? bar.Volume / duration : null);
        var rolling = package.FlowState.Rolling is { } r
            ? new RollingExtras(r.WindowBars, r.ElapsedSeconds, r.VolumePerSecond, r.StrictQuoteCoverage, r.StrictDeltaRatioClassified, r.EnrichedDeltaRatio, r.FallbackShare, r.Efficiency, r.SignedEfficiency, r.PathLength, r.WindowRange, r.PriceDisplacement, r.TradeUpdates, r.OiChange, r.OiChangePct)
            : null;

        var fut = _oi.GetValueOrDefault(_freeze.FutureToken);
        var futOi = new FuturesOiExtras(
            bar.OiOpen,
            bar.OiClose,
            bar.OiChange,
            fut?.CountIn(fut.ObservationTicks, bar.StartAvailableAtUtc, bar.EndAvailableAtUtc) ?? 0,
            fut?.CountIn(fut.ChangeTicks, bar.StartAvailableAtUtc, bar.EndAvailableAtUtc) ?? 0,
            fut?.AgeSeconds(fut.ObservationTicks, bar.EndAvailableAtUtc),
            fut is { ChangeTicks.Count: > 0 } ? fut.AgeSeconds(fut.ChangeTicks, bar.EndAvailableAtUtc) : null);

        var micro = package.Microstructure is { } m
            ? new MicrostructureExtras(m.Ofi, m.OfiTransitions, m.TobEnd, m.TobTimeWeighted, m.MicroDevEnd, m.MicroDevTimeWeighted, m.ValidBookSeconds, m.InvalidBookSeconds, m.TobUsableSeconds, m.BookStateChanges)
            : null;

        var sel = package.OptionBand.Selection;
        string? ceToken = null;
        string? peToken = null;
        if (sel is not null)
        {
            var ci = Array.IndexOf(sel.Strikes.ToArray(), sel.CenterStrike);
            if (ci >= 0 && ci < sel.Calls.Count && ci < sel.Puts.Count)
            {
                ceToken = sel.Calls[ci].Token;
                peToken = sel.Puts[ci].Token;
            }
        }

        var supp = package.OptionsSupplemental;
        var ceSeries = ceToken is null ? null : _oi.GetValueOrDefault(ceToken);
        var peSeries = peToken is null ? null : _oi.GetValueOrDefault(peToken);
        var centre = new CentreContractExtras(
            ceToken,
            peToken,
            sel?.CenterStrike,
            sel?.ExpiryDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            ceToken is not null && _previousCeToken is not null && !string.Equals(_previousCeToken, ceToken, StringComparison.Ordinal),
            supp?.CeOiStart,
            supp?.CeOiEnd,
            supp?.CeOiDelta,
            supp?.PeOiStart,
            supp?.PeOiEnd,
            supp?.PeOiDelta,
            ceSeries?.AgeSeconds(ceSeries.ObservationTicks, bar.EndAvailableAtUtc),
            ceSeries is { ChangeTicks.Count: > 0 } ? ceSeries.AgeSeconds(ceSeries.ChangeTicks, bar.EndAvailableAtUtc) : null,
            peSeries?.AgeSeconds(peSeries.ObservationTicks, bar.EndAvailableAtUtc),
            peSeries is { ChangeTicks.Count: > 0 } ? peSeries.AgeSeconds(peSeries.ChangeTicks, bar.EndAvailableAtUtc) : null,
            supp?.CeMidDelta,
            supp?.PeMidDelta,
            supp?.CePosition,
            supp?.PePosition,
            supp?.CeOfi,
            supp?.PeOfi,
            supp?.UnavailableReason ?? package.OptionBand.UnavailableReason);
        _previousCeToken = ceToken ?? _previousCeToken;

        var band = new BandBasketExtras(
            sel?.CenterStrike,
            sel?.Strikes ?? Array.Empty<double>(),
            package.OptionBand.BandRolled,
            _previousBandCenter,
            package.OptionBand.CallRolling?.OiChange,
            package.OptionBand.CallRolling?.OiChangePct,
            package.OptionBand.PutRolling?.OiChange,
            package.OptionBand.PutRolling?.OiChangePct);
        _previousBandCenter = sel?.CenterStrike ?? _previousBandCenter;

        return new BarExtras(flow, rolling, futOi, micro, centre, band, BuildSession(bar, bars), package.FlowState.State.ToString());
    }

    private SessionExtras BuildSession(ExactAdaptiveBar bar, IReadOnlyList<ExactAdaptiveBar> bars)
    {
        // Session extremes over COMPLETED bars up to this one (first occurrence wins), resolved to the tape for the instant.
        foreach (var b in bars.Where(b => b.BarSeq == bar.BarSeq))
        {
            if (_sessionHigh is null || b.High > _sessionHigh)
            {
                _sessionHigh = b.High;
                _sessionHighBar = b.BarSeq;
            }

            if (_sessionLow is null || b.Low < _sessionLow)
            {
                _sessionLow = b.Low;
                _sessionLowBar = b.BarSeq;
            }
        }

        // The running extremes are only updated when the bar being built is the newest one; replay the exact bar if a group completed several.
        if (_sessionHigh is null && bars.Count > 0)
        {
            _sessionHigh = bars.Max(b => b.High);
            _sessionLow = bars.Min(b => b.Low);
        }

        PriceExtreme? Resolve(double? price, int barSeq)
        {
            if (price is not { } p)
            {
                return null;
            }

            var b = bars.FirstOrDefault(x => x.BarSeq == barSeq);
            if (b is null)
            {
                return null;
            }

            var at = FirstTapeAt(p, b.StartAvailableAtUtc, b.EndAvailableAtUtc);
            return new PriceExtreme(p, at ?? b.EndAvailableAtUtc, barSeq);
        }

        PriceExtreme? WithBar(PriceExtreme? e)
        {
            if (e is null)
            {
                return null;
            }

            var b = bars.FirstOrDefault(x => x.EndAvailableAtUtc >= e.At && x.StartAvailableAtUtc <= e.At);
            b ??= bars.FirstOrDefault(x => x.EndAvailableAtUtc >= e.At);
            return e with { BarSeq = b?.BarSeq };
        }

        var orComplete = bar.EndAvailableAtUtc >= _freeze.SignalStartUtc;
        var open = bars.Count > 0 ? bars[0] : null;
        var spans = bar.StartAvailableAtUtc < _freeze.SignalStartUtc && bar.EndAvailableAtUtc >= _freeze.SignalStartUtc;
        return new SessionExtras(
            open?.Open,
            open?.BarSeq,
            Resolve(_sessionHigh, _sessionHighBar),
            Resolve(_sessionLow, _sessionLowBar),
            new OpeningRangeExtras(WithBar(_orHigh), WithBar(_orLow), _freeze.ObservationStartUtc, _freeze.SignalStartUtc, orComplete, _orUpdates),
            spans);
    }

    private DateTimeOffset? FirstTapeAt(double price, DateTimeOffset after, DateTimeOffset through)
    {
        int lo = 0, hi = _tape.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (_tape[mid].Ticks <= after.UtcTicks)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        for (var i = lo; i < _tape.Count && _tape[i].Ticks <= through.UtcTicks; i++)
        {
            if (_tape[i].Price == price)
            {
                return new DateTimeOffset(_tape[i].Ticks, TimeSpan.Zero);
            }
        }

        return null;
    }
}
