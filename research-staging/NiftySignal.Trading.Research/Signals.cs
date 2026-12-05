using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Core.Events;
using NiftySignal.Trading.Core.Instruments;
using NiftySignal.Trading.Core.Variants;

namespace NiftySignal.Trading.Research;

/// <summary>The dashboard metrics under test (one at a time; no composite). Definitions: docs/research/STANDALONE_METRICS_AUDIT.md.</summary>
public enum ResearchMetric
{
    /// <summary>Directional residual % = CE residual % - PE residual %, residual variant ATM+/-2 (the dashboard's default "BAND"), anchored on the fixed 09:30 basket.</summary>
    DirectionalResidualPct = 0,

    /// <summary>Straddle residual % = 100 x (CE residual + PE residual) / (CE base + PE base). Observational only in this checkpoint (it has no direction).</summary>
    StraddleResidualPct = 1,

    /// <summary>Futures 10-bar rolling strict delta ratio over total volume.</summary>
    FuturesRollingStrictRatio = 2,

    /// <summary>Relative CE-PE rolling strict ratio = CE side's rolling strict ratio - PE side's (dashboard "Relative roll strict"), NOTIONAL measurement (the dashboard default).</summary>
    RelativeRollingStrictRatio = 3,

    /// <summary>Futures 10-bar rolling return in basis points (price-only benchmark).</summary>
    FuturesRollingReturnBps = 4,
}

public enum ReferenceMode
{
    /// <summary>Current value against the mean of ALL prior valid readings since the signal start (09:30 IST), current excluded.</summary>
    SinceOpen = 0,

    /// <summary>Against the mean of the previous 10 valid readings, current excluded.</summary>
    Prev10 = 1,

    /// <summary>Against the mean of the previous 15 valid readings, current excluded (sensitivity).</summary>
    Prev15 = 2,

    /// <summary>Against zero (the sign of the level itself). No reference average, no extra warm-up.</summary>
    Zero = 3,
}

public enum Interpretation
{
    /// <summary>A positive difference means the bullish option side: buy CE; a negative one: buy PE.</summary>
    Continuation = 0,

    /// <summary>The opposite mapping: a positive difference buys PE; a negative one buys CE.</summary>
    Reversal = 1,
}

public enum SignalState
{
    /// <summary>Not defined: before the signal start, invalid/missing metric, or still warming up. Never trades, never exits.</summary>
    Undefined = 0,

    /// <summary>Exactly equal to the reference (or to zero). Never trades, never exits.</summary>
    Neutral = 1,

    Positive = 2,

    Negative = 3,
}

public static class SignalRules
{
    /// <summary>Prior valid readings required before any reference comparison (SinceOpen, Prev10, Prev15 alike), so that every reference mode starts at the same bar.</summary>
    public const int MinimumPriorReadings = 10;

    public static int WindowOf(ReferenceMode mode) => mode switch
    {
        ReferenceMode.Prev10 => 10,
        ReferenceMode.Prev15 => 15,
        _ => 0,
    };

    /// <summary>The option side the state asks for, or null when the state asks for nothing.</summary>
    public static OptionSide? SideOf(SignalState state, Interpretation interpretation)
        => state switch
        {
            SignalState.Positive => interpretation == Interpretation.Continuation ? OptionSide.Call : OptionSide.Put,
            SignalState.Negative => interpretation == Interpretation.Continuation ? OptionSide.Put : OptionSide.Call,
            _ => null,
        };
}

/// <summary>
/// Pure, causal signal state machine for ONE metric and ONE reference mode. It is fed the completed bars in order, once each. The current reading is
/// compared against a reference built only from EARLIER valid readings, and is added to the history only after the comparison.
/// <list type="bullet">
/// <item>A reading is valid when the bar is at/after the signal start, the bar itself is valid, and the metric value is finite. Invalid bars are not added to any history and yield <see cref="SignalState.Undefined"/>.</item>
/// <item>Zero reference: state = sign of the value (exactly 0 is Neutral); no warm-up beyond validity.</item>
/// <item>Other references: fewer than <see cref="SignalRules.MinimumPriorReadings"/> (and fewer than the window) prior valid readings yields Undefined; otherwise state = sign(value - mean(reference)), exactly 0 is Neutral.</item>
/// <item>Means are equal-weight per bar ("bar-based baseline"), plain double sums in reading order.</item>
/// </list>
/// </summary>
public sealed class SignalStateMachine(ReferenceMode mode)
{
    private readonly Queue<double> _window = new();
    private double _windowSum;
    private double _allSum;
    private int _allCount;

    public ReferenceMode Mode { get; } = mode;

    public int ValidReadings => _allCount;

    public SignalState Step(bool signalStarted, bool barValid, double? value, out double? reference)
    {
        reference = null;
        if (!signalStarted || !barValid || value is not { } v || !double.IsFinite(v))
        {
            return SignalState.Undefined;
        }

        SignalState state;
        if (Mode == ReferenceMode.Zero)
        {
            state = v > 0d ? SignalState.Positive : v < 0d ? SignalState.Negative : SignalState.Neutral;
            reference = 0d;
        }
        else
        {
            var window = SignalRules.WindowOf(Mode);
            var needed = Math.Max(SignalRules.MinimumPriorReadings, window);
            if (_allCount < needed)
            {
                state = SignalState.Undefined;
            }
            else
            {
                var mean = Mode == ReferenceMode.SinceOpen ? _allSum / _allCount : _windowSum / _window.Count;
                reference = mean;
                var diff = v - mean;
                state = diff > 0d ? SignalState.Positive : diff < 0d ? SignalState.Negative : SignalState.Neutral;
            }
        }

        Append(v);
        return state;
    }

    private void Append(double v)
    {
        _allSum += v;
        _allCount++;
        var window = SignalRules.WindowOf(Mode);
        if (window > 0)
        {
            _window.Enqueue(v);
            _windowSum += v;
            if (_window.Count > window)
            {
                _windowSum -= _window.Dequeue();
            }
        }
    }
}

/// <summary>Derived bar metrics by bar sequence, filled at each bar's own availability instant (see <see cref="TradingRun.BarObserver"/>) and read by the research strategies.</summary>
public sealed class BarMetricsFeed
{
    private readonly Dictionary<long, BarMetrics> _byBar = new();
    private readonly Dictionary<long, BandContext> _bands = new();

    public void Add(TranslatedBar bar)
    {
        _byBar[bar.Event.BarSeq] = bar.Metrics;
        if (bar.Band is { } band)
        {
            _bands[bar.Event.BarSeq] = band;
        }
    }

    public BarMetrics? Get(long barSeq) => _byBar.TryGetValue(barSeq, out var m) ? m : null;

    public BandContext? GetBand(long barSeq) => _bands.TryGetValue(barSeq, out var b) ? b : null;
}

/// <summary>
/// One entry into a Positive or Negative state (from any other state) of one variant, with the option-band context of the bar. For the relative CE-PE
/// rolling ratio the band is re-centred on the futures price, so a crossing near a re-centre compares values built on different constituents:
/// <see cref="AffectedByRecentre"/> flags that (a re-centre at this bar, inside the 10-bar rolling window, or inside the reference readings). The frozen
/// rules are NOT changed by the flag; it is reported so the affected signals can be examined separately.
/// </summary>
public sealed record CrossingRecord(
    string VariantId,
    long BarSeq,
    DateTimeOffset BarAvailableAt,
    string From,
    string To,
    double? Value,
    double? Reference,
    double? CenterStrike,
    double? PreviousCenterStrike,
    bool BandRolledAtBar,
    int RollsInRollingWindow,
    int DistinctCentersInWindow,
    int ReferenceReadings,
    int RollsInReference,
    bool AffectedByRecentre);

public static class MetricExtractor
{
    public const string ResidualVariantName = "AtmPlusMinus2";

    /// <summary>Reads one metric from a bar's metrics; null when it is not available for that bar (never substituted).</summary>
    public static double? Read(ResearchMetric metric, BarMetrics m)
    {
        switch (metric)
        {
            case ResearchMetric.DirectionalResidualPct:
                return Residual(m) is { Available: true } d ? d.DirectionalResidualPct : null;
            case ResearchMetric.StraddleResidualPct:
                return Residual(m) is { Available: true } s ? s.StraddleResidualPct : null;
            case ResearchMetric.FuturesRollingStrictRatio:
                return m.FuturesRollingStrictDeltaRatioTotal;
            case ResearchMetric.RelativeRollingStrictRatio:
                return m.Call is { Available: true, NotionalRollingStrictDeltaRatioTotal: { } ce } && m.Put is { Available: true, NotionalRollingStrictDeltaRatioTotal: { } pe} ? ce - pe : null;
            case ResearchMetric.FuturesRollingReturnBps:
                return m.FuturesRollingReturnBps;
            default:
                throw new ArgumentOutOfRangeException(nameof(metric));
        }
    }

    public static ResidualMetrics? Residual(BarMetrics m) => m.Residuals.FirstOrDefault(r => r.Variant == ResidualVariantName);
}

/// <summary>
/// The research base strategy for one variant. It owns one <see cref="SignalStateMachine"/> and is therefore STATEFUL (one instance per variant, fed
/// every bar exactly once in order, which the engine guarantees); that is acceptable for a research run and is not used by the durable layer.
/// Valid exactly when the state asks for an option side; the engine's own gates (readiness, entry window 09:30 inclusive to 15:00 exclusive, premium
/// band 100-150, fresh quotes, capacity) still apply on top.
/// </summary>
public sealed class ResearchSignalStrategy : IBaseStrategy
{
    private readonly ResearchVariant _variant;
    private readonly BarMetricsFeed _feed;
    private readonly SignalStateMachine _machine;

    public ResearchSignalStrategy(ResearchVariant variant, BarMetricsFeed feed)
    {
        _variant = variant;
        _feed = feed;
        _machine = new SignalStateMachine(variant.Reference);
    }

    public string StrategyId => _variant.Id;

    public string Version => "research-standalone-v1";

    public SignalState State { get; private set; } = SignalState.Undefined;

    public double? LastValue { get; private set; }

    public double? LastReference { get; private set; }

    public long LastBarSeq { get; private set; }

    /// <summary>Availability instant of the latest completed bar: the earliest moment its signal can be acted on.</summary>
    public DateTimeOffset LastBarAvailableAt { get; private set; }

    public List<CrossingRecord> Crossings { get; } = new();

    private SignalState _runState = SignalState.Undefined;

    /// <summary>Consecutive ready bars in the current non-zero state (0 when the latest bar was neutral, undefined or not ready).</summary>
    public int ConfirmedRun { get; private set; }

    private readonly List<bool> _rolledHistory = new();
    private SignalState _previousState = SignalState.Undefined;
    private double? _previousCenter;

    /// <summary>Bars at/after the signal start per resulting state (explains zero-trade sessions: how often the signal was undefined, neutral, positive, negative).</summary>
    public Dictionary<SignalState, int> StateCounts { get; } = Enum.GetValues<SignalState>().ToDictionary(s => s, _ => 0);

    public int ValidReadings => _machine.ValidReadings;

    /// <summary>The option side the latest completed bar asked for; null when it asked for nothing (undefined or neutral).</summary>
    public OptionSide? WantedSide => SignalRules.SideOf(State, _variant.Interpretation);

    public StrategyValidity OnBar(BarCompletedEvent bar)
    {
        var info = bar.Info;
        var metrics = _feed.Get(bar.BarSeq);
        double? value = metrics is null ? null : MetricExtractor.Read(_variant.Metric, metrics);
        var validBefore = _machine.ValidReadings;
        var priorRolled = _rolledHistory.ToList();
        State = _machine.Step(info?.SignalStarted ?? false, info?.IsValid ?? false, value, out var reference);
        LastValue = value;
        LastReference = reference;
        LastBarSeq = bar.BarSeq;
        LastBarAvailableAt = bar.AvailableAt;
        var band = _feed.GetBand(bar.BarSeq);
        if (State is SignalState.Positive or SignalState.Negative && State != _previousState)
        {
            var window = SignalRules.WindowOf(_variant.Reference);
            var used = _variant.Reference == ReferenceMode.Zero ? new List<bool>() : window == 0 ? priorRolled : priorRolled.TakeLast(window).ToList();
            var rollsInReference = used.Count(x => x);
            var rolling = band?.RollsInWindow ?? 0;
            Crossings.Add(new CrossingRecord(
                _variant.Id,
                bar.BarSeq,
                bar.AvailableAt,
                _previousState.ToString(),
                State.ToString(),
                value,
                reference,
                band?.CenterStrike,
                _previousCenter,
                band?.BandRolled ?? false,
                rolling,
                band is null ? 0 : band.WindowCenters.Where(c => c is not null).Distinct().Count(),
                used.Count,
                rollsInReference,
                (band?.BandRolled ?? false) || rolling > 0 || rollsInReference > 0));
        }

        if (_machine.ValidReadings > validBefore)
        {
            _rolledHistory.Add(band?.BandRolled ?? false);
        }

        _previousState = State;
        _previousCenter = band?.CenterStrike ?? _previousCenter;
        if (info?.SignalStarted ?? false)
        {
            StateCounts[State]++;
        }

        // Persistence: consecutive completed bars that are ready and carry the same non-zero directional state. Neutral, undefined,
        // not-ready or opposite readings reset it (an opposite reading starts a new run of 1). Entry only; exits keep reading WantedSide.
        var ready = info?.Ready ?? false;
        if (ready && State is SignalState.Positive or SignalState.Negative)
        {
            ConfirmedRun = State == _runState ? ConfirmedRun + 1 : 1;
            _runState = State;
        }
        else
        {
            ConfirmedRun = 0;
            _runState = SignalState.Undefined;
        }

        return WantedSide is { } side && ConfirmedRun >= _variant.Persistence
            ? new StrategyValidity(true, side, $"{_variant.Metric}:{State}")
            : new StrategyValidity(false, OptionSide.Call, $"{_variant.Metric}:{State}");
    }
}
