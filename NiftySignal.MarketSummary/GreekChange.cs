namespace NiftySignal.MarketSummary;

/// <summary>
/// The Day window's baseline of one contract and one Greek: its first valid observation of the session, the start or the end value of bar <see cref="BarSeq"/>. <see cref="Value"/> is the stored value (Delta keeps
/// its sign here). <see cref="At"/> is that bar boundary's availability time, null when the caller gave no bar times.
/// </summary>
public sealed record GreekBaseline(string Contract, string Token, int BarSeq, bool AtBarStart, double Value, DateTimeOffset? At)
{
    static readonly TimeSpan Ist = new(5, 30, 0);
    static readonly TimeSpan SessionOpenIst = new(9, 15, 0);

    /// <summary>True unless the baseline is the session's opening observation (the start of bar 1).</summary>
    public bool Delayed => BarSeq != 1 || !AtBarStart;

    /// <summary>Time from the 09:15 IST session open to the baseline observation.</summary>
    public TimeSpan? Delay => At is { } at ? at - new DateTimeOffset(at.ToOffset(Ist).Date + SessionOpenIst, Ist) : null;

    public string Where => $"{(AtBarStart ? "start" : "end")} of bar {BarSeq}";
}

/// <summary>
/// One side (CE or PE) of one Greek change: <see cref="Change"/> is the arithmetic mean, in percent, of the percentage changes of the contracts whose two endpoints are valid; every contract has the same
/// weight. <see cref="Excluded"/> names every contract of the side that did not contribute, with the reason. <see cref="Baselines"/> is set for the Day window only: one entry per contract whose baseline
/// could be established (including a contract that is excluded for another reason).
/// </summary>
public sealed record GreekSide(Metric Change, int Valid, int Expected, IReadOnlyList<string> Excluded, IReadOnlyList<GreekBaseline>? Baselines = null)
{
    public bool Full => Expected > 0 && Valid == Expected;
}

/// <summary>CE and PE of one Greek over one window. <see cref="Direction"/> = average CE % change − average PE % change (percentage points); unavailable unless BOTH sides have a valid contract.</summary>
public sealed record GreekChange(GreekSide Ce, GreekSide Pe)
{
    public Metric Direction => Ce.Change.Raw is { } c && Pe.Change.Raw is { } p ? Percent(c - p) : Metric.None;

    /// <summary>The value already IS a percentage: <see cref="Metric.Ratio"/> repeats it (denominator 100), so nothing is multiplied by 100 a second time.</summary>
    internal static Metric Percent(double value) => new(value, value, 100d);

    public int Valid => Ce.Valid + Pe.Valid;

    public int Expected => Ce.Expected + Pe.Expected;

    public CoverageStatus Status => Direction.Raw is null ? CoverageStatus.Insufficient : Ce.Full && Pe.Full ? CoverageStatus.Full : CoverageStatus.Partial;
}

/// <summary>
/// IV, Delta (magnitude) and Vega changes of one grid / window, with the two bar boundaries they compare: the end of bar <see cref="StartBar"/> (0 = the session start) and the end of bar <see cref="EndBar"/>.
/// With <see cref="SessionBaseline"/> (the Day window) the start is not one common boundary: each contract and Greek has its own <see cref="GreekBaseline"/>.
/// </summary>
public sealed record GreekChanges(int StartBar, int EndBar, GreekChange Iv, GreekChange Delta, GreekChange Vega, bool SessionBaseline = false);

/// <summary>
/// Per-contract percentage change, then the equally weighted mean per side (owner decision, 2026-11-28):
///   IV    100 × (current − previous) / previous
///   Delta 100 × (|current| − |previous|) / |previous|
///   Vega  100 × (current − previous) / previous
/// Fixed windows: previous is the SAME contract's value at the end of bar (end − N); when N reaches the first bar it is the stored start value of bar 1. Nothing else stands in for a missing endpoint: no other
/// bar, strike, expiry or token.
/// Day window (owner decision, 2026-11-28, second): previous is the contract's FIRST VALID observation of the session for that Greek, reading bar 1 start, bar 1 end, bar 2 start, ... up to the end bar. It is
/// established per contract and per Greek and, being derived only from stored rows, stays the same for every later bar and after a restart. Every bar up to the baseline must have a verified row; otherwise an
/// earlier observation could still appear, so the baseline is not established. A contract whose first valid observation is the end boundary itself has nothing to compare and is excluded.
/// A start of zero (or negative, for IV and Vega) and any non-finite input or result excludes the contract. There is no small-denominator threshold and no clamp.
/// </summary>
public static class GreekChangeCalculator
{
    enum Greek { Iv, Delta, Vega }

    public static GreekChanges Compute(IReadOnlyList<BasketContract> contracts, ContractHistory history, int fromBar, int endBar, bool sessionBaseline = false) => new(
        sessionBaseline ? 0 : fromBar - 1, endBar,
        Change(contracts, history, fromBar, endBar, Greek.Iv, sessionBaseline),
        Change(contracts, history, fromBar, endBar, Greek.Delta, sessionBaseline),
        Change(contracts, history, fromBar, endBar, Greek.Vega, sessionBaseline),
        sessionBaseline);

    static GreekChange Change(IReadOnlyList<BasketContract> contracts, ContractHistory history, int fromBar, int endBar, Greek greek, bool sessionBaseline) =>
        new(Side(contracts, history, fromBar, endBar, greek, sessionBaseline, isCall: true), Side(contracts, history, fromBar, endBar, greek, sessionBaseline, isCall: false));

    static GreekSide Side(IReadOnlyList<BasketContract> contracts, ContractHistory history, int fromBar, int endBar, Greek greek, bool sessionBaseline, bool isCall)
    {
        var sum = 0d;
        var valid = 0;
        var expected = 0;
        var excluded = new List<string>();
        var baselines = sessionBaseline ? new List<GreekBaseline>() : null;
        foreach (var c in contracts)
        {
            if (c.IsCall != isCall) continue;
            expected++;
            var name = $"{(isCall ? "CE" : "PE")} {(c.Strike is { } k ? k.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : $"offset {c.Offset:+0;-0;0}")}";
            var (pct, reason) = c.Token is null ? (null, "contract not resolved in the frozen universe")
                : baselines is null ? Contract(c.Token, history, fromBar, endBar, greek)
                : SessionContract(name, c.Token, history, endBar, greek, baselines);
            if (pct is { } p) { sum += p; valid++; }
            else excluded.Add($"{name}{(c.Token is null ? "" : $" [{c.Token}]")}: {reason}");
        }

        return new GreekSide(valid == 0 ? Metric.None : GreekChange.Percent(sum / valid), valid, expected, excluded, baselines);
    }

    static (double? Pct, string Reason) Contract(string token, ContractHistory history, int fromBar, int endBar, Greek greek)
    {
        var startBar = fromBar > 1 ? fromBar - 1 : 1;
        if (history.Get(token, startBar) is not { } first) return (null, $"no verified row for start boundary bar {startBar}");
        if (history.Get(token, endBar) is not { } last) return (null, $"no verified row for end bar {endBar}");
        var previous = fromBar > 1 ? EndValue(first, greek) : StartValue(first, greek);
        return Percentage(previous, EndValue(last, greek), fromBar > 1 ? $"end of bar {startBar}" : "session start", endBar, greek);
    }

    static (double? Pct, string Reason) SessionContract(string name, string token, ContractHistory history, int endBar, Greek greek, List<GreekBaseline> baselines)
    {
        for (var bar = 1; bar <= endBar; bar++)
        {
            if (history.Get(token, bar) is not { } row) return (null, $"no baseline: no verified row for bar {bar}, so the first valid observation of the session is not established");
            var atStart = Usable(StartValue(row, greek), greek);
            if (!atStart && !Usable(EndValue(row, greek), greek)) continue;
            var value = (atStart ? StartValue(row, greek) : EndValue(row, greek))!.Value;
            var at = history.BarTimes is { } times && times.TryGetValue(bar, out var t) ? atStart ? t.Start : t.End : (DateTimeOffset?)null;
            var baseline = new GreekBaseline(name, token, bar, atStart, value, at);
            baselines.Add(baseline);
            if (!atStart && bar == endBar) return (null, $"first valid observation of the session is the end of bar {endBar} itself; nothing to compare yet");
            if (history.Get(token, endBar) is not { } last) return (null, $"no verified row for end bar {endBar}");
            return Percentage(value, EndValue(last, greek), baseline.Where, endBar, greek);
        }

        return (null, $"no baseline: no valid observation in bars 1 to {endBar}");
    }

    static double? StartValue(ContractBar b, Greek greek) => greek switch { Greek.Iv => b.IvStart, Greek.Delta => b.DeltaStart, _ => b.VegaStart };

    static double? EndValue(ContractBar b, Greek greek) => greek switch { Greek.Iv => b.IvEnd, Greek.Delta => b.DeltaEnd, _ => b.VegaEnd };

    /// <summary>A value that can serve as a starting value: finite, and above zero (Delta: its magnitude above zero).</summary>
    static bool Usable(double? value, Greek greek) => value is { } v && double.IsFinite(v) && (greek == Greek.Delta ? Math.Abs(v) : v) > 0d;

    static (double? Pct, string Reason) Percentage(double? previous, double? current, string where, int endBar, Greek greek)
    {
        if (previous is not { } a) return (null, $"no value at the {where} (no fresh quote, solution or Greek)");
        if (current is not { } b) return (null, $"no value at the end of bar {endBar} (no fresh quote, solution or Greek)");
        if (!double.IsFinite(a) || !double.IsFinite(b)) return (null, "non-finite value");
        if (greek == Greek.Delta) { a = Math.Abs(a); b = Math.Abs(b); }
        else if (b < 0d) return (null, $"negative value at the end of bar {endBar}");
        if (!(a > 0d)) return (null, $"start value at the {where} is {(a == 0d ? "zero" : "negative")}");
        var pct = 100d * (b - a) / a;
        return double.IsFinite(pct) ? (pct, "") : (null, "non-finite percentage");
    }
}
