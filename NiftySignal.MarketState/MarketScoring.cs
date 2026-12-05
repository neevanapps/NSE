namespace NiftySignal.MarketState;

/// <summary>Result of scoring one window. Any value is null (never 0) when it cannot be published: strict complete case, no renormalization, no substitution.</summary>
public sealed record WindowScore(
    IReadOnlyDictionary<string, double?> S,
    double? Futures, double? Options, double? Composite, double? Pressure, double? MagnitudeAgreement, double? SignConsensus)
{
    public bool CompositeAvailable => Composite.HasValue;
}

public static class MarketScoring
{
    /// <summary>S = 100 * tanh(1.09861228866811 * x / ref). Null for a missing/non-finite input or an unusable reference.</summary>
    public static double? Squash(double? x, double reference)
    {
        if (x is null || !double.IsFinite(x.Value) || !double.IsFinite(reference) || reference <= 0) return null;
        return 100.0 * Math.Tanh(Methodology.TanhConstant * x.Value / reference);
    }

    /// <summary>Score input per metric: the calculator's raw value for the three raw metrics, otherwise Num/Den x 100 (null when the denominator is not positive).</summary>
    public static double? ScoreInput(string metric, double? raw, double? num, double? den)
    {
        if (Methodology.ScoreInput(metric) == "raw") return raw is { } r && double.IsFinite(r) ? r : null;
        if (num is null || den is null || !double.IsFinite(num.Value) || !double.IsFinite(den.Value) || den.Value <= 0) return null;
        return num.Value / den.Value * 100.0;
    }

    /// <summary>Combine nine scores. Futures needs all four, Options all five, the composite all nine. Pressure and agreements need all nine.</summary>
    public static WindowScore Combine(IReadOnlyDictionary<string, double?> s)
    {
        double? Side(IReadOnlyDictionary<string, int> sixths, string[] metrics)
        {
            double acc = 0;
            foreach (var m in metrics) { if (!s.TryGetValue(m, out var v) || v is null) return null; acc += sixths[m] * v.Value; }
            return acc / 6.0;
        }
        var f = Side(Methodology.FuturesSixths, Methodology.FuturesMetrics);
        var o = Side(Methodology.OptionsSixths, Methodology.OptionsMetrics);
        if (f is null || o is null) return new WindowScore(s, f, o, null, null, null, null);
        double c = 0, pressure = 0, sign = 0;
        foreach (var m in Methodology.Metrics)
        {
            var w = Methodology.CompositeTwelfths[m] / 12.0; var v = s[m]!.Value;
            c += w * v; pressure += w * Math.Abs(v); sign += w * Math.Sign(v);
        }
        c = (f.Value + o.Value) / 2.0;
        double? ma = pressure > 0 ? 100.0 * Math.Abs(c) / pressure : null;
        return new WindowScore(s, f, o, c, pressure, ma, 100.0 * Math.Abs(sign));
    }
}
