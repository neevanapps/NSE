using System.Globalization;
using System.Text;

namespace NiftySignal.Trading.Research;

/// <summary>
/// One cell of the descriptive straddle-residual outcome study: sums (not means) so that sessions pool exactly. The straddle residual has NO direction, so the
/// outcomes measured here are direction-free: how far the futures moved in absolute terms, how wide the forward futures range was, and how the straddle
/// residual itself changed afterwards.
/// </summary>
public sealed record StraddleCell(
    string Reference,
    string State,
    string Scope,
    int HorizonMinutes,
    int N,
    double SumAbsMoveBps,
    double SumRangeBps,
    int ResidualN,
    double SumResidualChange,
    double SumAbsResidualChange);

public sealed record StraddleStudyResult(string TradeDate, bool IsExpiryDay, int StraddleBars, IReadOnlyList<StraddleCell> Cells);

/// <summary>
/// Descriptive study, SEPARATE from the 32 trading variants and never turned into trades. For each reference form (since 09:30, previous 10, previous 15,
/// zero) and each state of the straddle residual relative to it (Positive = above the reference, Negative = below, Neutral = equal, Any = every defined bar),
/// it measures at the horizons 15, 30 and 60 minutes after the bar's end:
/// the absolute futures move in bps (bar close to the first bar close at or after the horizon), the forward futures range in bps, and the change of the
/// straddle residual itself. A horizon whose end would pass 15:10 IST, or that the data does not reach, is UNAVAILABLE for that bar: never shortened.
/// Scopes: <c>AllBars</c> (every bar in the state; consecutive bars overlap heavily, so N overstates the independent information) and <c>Crossings</c>
/// (only the bar at which the state is entered from a different state). No significance is claimed and no direction is invented.
/// </summary>
public static class StraddleStudy
{
    public static readonly IReadOnlyList<int> HorizonsMinutes = new[] { 15, 30, 60 };

    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    private static readonly TimeSpan LastHorizonEnd = new(15, 10, 0);

    public static StraddleStudyResult Compute(string tradeDate, bool isExpiryDay, IReadOnlyList<MetricRow> rows)
    {
        var cells = new Dictionary<(string Ref, string State, string Scope, int H), double[]>();
        double[] Cell(string reference, string state, string scope, int h)
        {
            if (!cells.TryGetValue((reference, state, scope, h), out var c))
            {
                cells[(reference, state, scope, h)] = c = new double[6];       // N, sumAbsMove, sumRange, residualN, sumResidualChange, sumAbsResidualChange
            }

            return c;
        }

        var straddleBars = rows.Count(r => r.SignalStarted && r.BarValid && r.StraddleResidualPct is { } v && double.IsFinite(v));
        foreach (var mode in Enum.GetValues<ReferenceMode>())
        {
            var machine = new SignalStateMachine(mode);
            var previous = SignalState.Undefined;
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var state = machine.Step(row.SignalStarted, row.BarValid, row.StraddleResidualPct, out _);
                var entered = state != previous && state is SignalState.Positive or SignalState.Negative;
                previous = state;
                if (state is SignalState.Undefined)
                {
                    continue;
                }

                foreach (var h in HorizonsMinutes)
                {
                    var j = ForwardIndex(rows, i, h);
                    if (j < 0)
                    {
                        continue;
                    }

                    var close0 = rows[i].FuturesClose;
                    if (close0 <= 0d)
                    {
                        continue;
                    }

                    var abs = Math.Abs(rows[j].FuturesClose - close0) / close0 * 10_000d;
                    var high = double.NegativeInfinity;
                    var low = double.PositiveInfinity;
                    for (var k = i + 1; k <= j; k++)
                    {
                        high = Math.Max(high, rows[k].FuturesHigh);
                        low = Math.Min(low, rows[k].FuturesLow);
                    }

                    var range = (high - low) / close0 * 10_000d;
                    double? change = rows[j].BarValid && rows[j].StraddleResidualPct is { } later && double.IsFinite(later) && row.StraddleResidualPct is { } now ? later - now : null;
                    foreach (var scope in entered ? new[] { "AllBars", "Crossings" } : new[] { "AllBars" })
                    {
                        foreach (var s in new[] { state.ToString(), "Any" })
                        {
                            var c = Cell(mode.ToString(), s, scope, h);
                            c[0]++;
                            c[1] += abs;
                            c[2] += range;
                            if (change is { } d)
                            {
                                c[3]++;
                                c[4] += d;
                                c[5] += Math.Abs(d);
                            }
                        }
                    }
                }
            }
        }

        var list = cells
            .OrderBy(k => k.Key.Ref, StringComparer.Ordinal).ThenBy(k => k.Key.State, StringComparer.Ordinal).ThenBy(k => k.Key.Scope, StringComparer.Ordinal).ThenBy(k => k.Key.H)
            .Select(k => new StraddleCell(k.Key.Ref, k.Key.State, k.Key.Scope, k.Key.H, (int)k.Value[0], k.Value[1], k.Value[2], (int)k.Value[3], k.Value[4], k.Value[5]))
            .ToList();
        return new StraddleStudyResult(tradeDate, isExpiryDay, straddleBars, list);
    }

    /// <summary>Index of the first bar whose end is at/after <paramref name="horizonMinutes"/> past bar i's end and not later than 15:10 IST; -1 when there is none.</summary>
    public static int ForwardIndex(IReadOnlyList<MetricRow> rows, int i, int horizonMinutes)
    {
        var target = rows[i].EndAvailableAtUtc.AddMinutes(horizonMinutes);
        for (var j = i + 1; j < rows.Count; j++)
        {
            if (rows[j].EndAvailableAtUtc >= target)
            {
                return rows[j].EndAvailableAtUtc.ToOffset(Ist).TimeOfDay <= LastHorizonEnd ? j : -1;
            }
        }

        return -1;
    }

    /// <summary>Pools the per-session cells (sums add exactly) and renders the descriptive tables.</summary>
    public static string Markdown(IReadOnlyList<StraddleStudyResult> sessions)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("## Straddle residual %: descriptive outcome study (no direction, not a trading variant)");
        sb.AppendLine();
        sb.AppendLine("Development data. For each reference form and state of the straddle residual relative to it, the table gives the mean absolute forward futures move (bps), the mean forward futures range (bps) and the mean forward change of the straddle residual itself (percent points), at 15/30/60 minutes after the bar. `Any` is every defined bar (the baseline to compare with). Horizons past 15:10 IST or beyond the data are unavailable, never shortened. Consecutive bars overlap, so `AllBars` N overstates independent information; `Crossings` counts only entries into the state. No significance is claimed.");
        sb.AppendLine();
        foreach (var scope in new[] { "AllBars", "Crossings" })
        {
            sb.AppendLine($"### Scope: {scope}");
            sb.AppendLine();
            sb.AppendLine("| Reference | State | Horizon min | N | Mean abs move bps | Mean range bps | Residual-change N | Mean residual change | Mean abs residual change |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|");
            var pooled = sessions.SelectMany(s => s.Cells).Where(c => c.Scope == scope)
                .GroupBy(c => (c.Reference, c.State, c.HorizonMinutes))
                .OrderBy(g => g.Key.Reference, StringComparer.Ordinal).ThenBy(g => g.Key.State, StringComparer.Ordinal).ThenBy(g => g.Key.HorizonMinutes);
            foreach (var g in pooled)
            {
                var n = g.Sum(c => c.N);
                var rn = g.Sum(c => c.ResidualN);
                sb.AppendLine(inv, $"| {g.Key.Reference} | {g.Key.State} | {g.Key.HorizonMinutes} | {n} | {Mean(g.Sum(c => c.SumAbsMoveBps), n)} | {Mean(g.Sum(c => c.SumRangeBps), n)} | {rn} | {Mean(g.Sum(c => c.SumResidualChange), rn)} | {Mean(g.Sum(c => c.SumAbsResidualChange), rn)} |");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string Mean(double sum, int n) => n == 0 ? "n/a" : (sum / n).ToString("F3", CultureInfo.InvariantCulture);
}
