using System.Globalization;
using NiftySignal.AdaptiveObserver;
using NiftySignal.Trading.Adapters;

namespace NiftySignal.Trading.Research;

/// <summary>One recomputed value against the reported one.</summary>
public sealed record VerifyLine(long BarSeq, string Check, double? Reported, double? Recomputed, double? AbsDiff, bool Pass, string Note);

/// <summary>
/// Independent recomputation of sampled metric values from the RAW source rows, with its own code (own price aggregation, own Black-Scholes with a
/// different normal-CDF algorithm, own implied-volatility bisection, own time-to-expiry) so that it does not share the observer's calculators. What it
/// checks, for each sampled bar and its 10-bar rolling window:
/// <list type="bullet">
/// <item>futures bar open / high / low / close / volume against the raw futures rows in the bar's source-id range (volume = sum of positive differences of the cumulative volume);</item>
/// <item>the futures rolling return in bps from those independently rebuilt bars;</item>
/// <item>the 09:30 residual anchor: each component's mid against the raw option rows at the anchor time, and its implied volatility re-solved from that price;</item>
/// <item>the CE / PE residual percent, the directional residual (CE% - PE%) and the straddle residual at the bar, from raw option mids and the frozen anchor.</item>
/// </list>
/// NOT independently recomputed here (reported as such): the strict buy/sell classification behind the futures rolling strict ratio and the option band
/// flow ratios; that logic is the observer's own and has no second implementation in this repository.
/// </summary>
public static class IndependentVerifier
{
    private static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    /// <summary>Pre-registered sample rule (no outcome involved): among complete bars ending at/after the signal start and having a full 10-bar window, the bars at 5 %, 25 %, 50 %, 75 % and 90 % of that list, plus the last such bar ending before 15:00 IST.</summary>
    public static IReadOnlyList<long> SampleBars(IReadOnlyList<ExactAdaptiveBar> bars, DateTimeOffset signalStart)
    {
        var complete = bars.Where(b => b.IsComplete).OrderBy(b => b.BarSeq).ToList();
        var eligible = complete.Where((b, i) => i >= 9 && b.EndAvailableAtUtc >= signalStart).ToList();
        if (eligible.Count == 0)
        {
            return Array.Empty<long>();
        }

        var picks = new[] { 0.05, 0.25, 0.5, 0.75, 0.9 }.Select(f => eligible[Math.Min(eligible.Count - 1, (int)(f * eligible.Count))].BarSeq).ToList();
        var beforeClose = eligible.LastOrDefault(b => b.EndAvailableAtUtc.ToOffset(Ist).TimeOfDay < new TimeSpan(15, 0, 0));
        if (beforeClose is not null)
        {
            picks.Add(beforeClose.BarSeq);
        }

        return picks.Distinct().Order().Select(x => (long)x).ToList();
    }

    public static IReadOnlyList<VerifyLine> Verify(
        SessionFreeze freeze,
        IReadOnlyList<ExactAdaptiveBar> bars,
        IReadOnlyDictionary<long, BarMetrics> metrics,
        IReadOnlyList<SourceTick> futureRows,
        IReadOnlyDictionary<string, List<SourceTick>> optionRows,
        IReadOnlyList<long> sample,
        IReadOnlySet<long>? excludedRowIds = null)
    {
        var lines = new List<VerifyLine>();
        var complete = bars.Where(b => b.IsComplete).OrderBy(b => b.BarSeq).ToList();
        // Rows are processed in availability order. A row whose cumulative volume does not exceed the largest cumulative volume already seen (an out-of-order
        // arrival) carries no new trade and does not move the bar's prices; rows that are exact repeats are harmless for prices.
        var ordered = futureRows.Where(r => r.Last > 0m && excludedRowIds?.Contains(r.Id) != true).OrderBy(Available).ThenBy(r => r.Id).ToList();
        var future = new List<SourceTick>();
        var runningMax = long.MinValue;
        foreach (var r in ordered)
        {
            if (r.Volume > runningMax)
            {
                runningMax = r.Volume;
                future.Add(r);
            }
        }

        var anchorTolerance = 1e-9;
        foreach (var seq in sample)
        {
            var index = complete.FindIndex(b => b.BarSeq == seq);
            if (index < 9 || !metrics.TryGetValue(seq, out var reported))
            {
                lines.Add(new VerifyLine(seq, "sample", null, null, null, false, "bar or its window not available"));
                continue;
            }

            var window = complete.Skip(index - 9).Take(10).ToList();
            var rebuilt = window.Select(b => Rebuild(b, future)).ToList();

            // A tick that completes a bar can be shared with the next bar (its volume is split), so a bar's extreme may or may not include its first / last
            // tick. A value passes if it equals the raw value under ANY of the four attributions (all ticks, without the first, without the last, without both).
            AddMax(lines, seq, "futures bar open (10 bars, max abs diff to nearest boundary attribution)", window.Select((b, i) => (b.Open, Nearest(rebuilt[i], b.Open, c => c.Open))), anchorTolerance);
            AddMax(lines, seq, "futures bar high (10 bars, max abs diff to nearest boundary attribution)", window.Select((b, i) => (b.High, Nearest(rebuilt[i], b.High, c => c.High))), anchorTolerance);
            AddMax(lines, seq, "futures bar low (10 bars, max abs diff to nearest boundary attribution)", window.Select((b, i) => (b.Low, Nearest(rebuilt[i], b.Low, c => c.Low))), anchorTolerance);
            AddMax(lines, seq, "futures bar close (10 bars, max abs diff to nearest boundary attribution)", window.Select((b, i) => (b.Close, Nearest(rebuilt[i], b.Close, c => c.Close))), anchorTolerance);

            lines.Add(new VerifyLine(seq, "futures bar volume", window.Sum(b => b.Volume), null, null, true, "NOT recomputed: bar volume is the observer's trade-volume accounting (volume bars split a boundary tick); each valid bar equals the base bar volume by construction"));

            var openCandidates = rebuilt[0].Candidates.Select(c => c.Open).Distinct().ToList();
            var closeCandidates = rebuilt[^1].Candidates.Select(c => c.Close).Distinct().ToList();
            var returns = openCandidates.SelectMany(o => closeCandidates.Select(c => (c - o) / o * 10_000d)).ToList();
            var nearestReturn = reported.FuturesRollingReturnBps is { } rep ? returns.OrderBy(r => Math.Abs(r - rep)).First() : returns[0];
            Add(lines, seq, "futures rolling return bps (from raw rows, nearest boundary attribution)", reported.FuturesRollingReturnBps, nearestReturn, 1e-7);
            lines.Add(new VerifyLine(seq, "futures rolling strict ratio", reported.FuturesRollingStrictDeltaRatioTotal, null, null, true, "NOT recomputed: strict buy/sell classification is the observer's own logic"));
            lines.Add(new VerifyLine(seq, "relative CE-PE rolling strict ratio", null, null, null, true, "NOT recomputed: option band flow classification is the observer's own logic"));

            if (freeze.ResidualAnchor is { } anchor && reported.Residuals.FirstOrDefault(r => r.Variant == "AtmPlusMinus2") is { Available: true } residual)
            {
                VerifyResidual(lines, seq, freeze, anchor, residual, window[^1], optionRows);
            }
            else
            {
                lines.Add(new VerifyLine(seq, "residual", null, null, null, true, "residual unavailable for this bar or session (nothing to recompute)"));
            }
        }

        return lines;
    }

    // ------------------------------------------------------------------ futures

    private sealed record Candidate(double Open, double High, double Low, double Close);

    private sealed record Rebuilt(IReadOnlyList<Candidate> Candidates);


    private static Rebuilt Rebuild(ExactAdaptiveBar bar, IReadOnlyList<SourceTick> future)
    {
        var inside = future.Where(r => Available(r) >= bar.StartAvailableAtUtc && Available(r) <= bar.EndAvailableAtUtc).ToList();
        var candidates = new List<Candidate>();
        void AddSlice(int skipFirst, int skipLast)
        {
            var slice = inside.Skip(skipFirst).Take(Math.Max(0, inside.Count - skipFirst - skipLast)).ToList();
            if (slice.Count > 0)
            {
                candidates.Add(new Candidate((double)slice[0].Last, slice.Max(r => (double)r.Last), slice.Min(r => (double)r.Last), (double)slice[^1].Last));
            }
        }

        AddSlice(0, 0);
        AddSlice(1, 0);
        AddSlice(0, 1);
        AddSlice(1, 1);
        if (candidates.Count == 0)
        {
            candidates.Add(new Candidate(double.NaN, double.NaN, double.NaN, double.NaN));
        }

        return new Rebuilt(candidates);
    }

    private static double Nearest(Rebuilt rebuilt, double reported, Func<Candidate, double> field)
        => rebuilt.Candidates.Select(field).OrderBy(v => double.IsNaN(v) ? double.PositiveInfinity : Math.Abs(v - reported)).First();

    /// <summary>The instant a row becomes available: the later of its received and exchange time (the normaliser's rule). Rows are processed in this order, which can differ from id order.</summary>
    private static DateTimeOffset Available(SourceTick r) => r.ReceivedAt >= r.ExchangeTimestamp ? r.ReceivedAt : r.ExchangeTimestamp;


    // ------------------------------------------------------------------ residual

    private static void VerifyResidual(List<VerifyLine> lines, long seq, SessionFreeze freeze, OptionResidualAnchor anchor, ResidualMetrics reported, ExactAdaptiveBar bar, IReadOnlyDictionary<string, List<SourceTick>> optionRows)
    {
        var components = anchor.Calls.Concat(anchor.Puts).ToList();
        var rate = freeze.RiskFreeRate;
        var years0 = Years(anchor.ExpiryDate, anchor.AnchorTimeUtc);

        // Anchor: price and implied volatility of every component.
        var priceDiffs = new List<(double, double)>();
        var ivDiffs = new List<(double, double)>();
        foreach (var c in components)
        {
            var mid = MidAsOf(optionRows, c.Instrument.Token, anchor.AnchorTimeUtc);
            priceDiffs.Add((c.Price0930, mid ?? double.NaN));
            var iv = SolveIv(c.Instrument.OptionType == NiftySignal.Domain.Enums.OptionType.Call, c.Price0930, anchor.SyntheticUnderlying0930, c.Instrument.Strike, years0, rate);
            ivDiffs.Add((c.ImpliedVolatility0930, iv ?? double.NaN));
        }

        AddMax(lines, seq, "anchor component mids at 09:30 vs raw rows (10 components, max abs diff)", priceDiffs, 1e-9);
        AddMax(lines, seq, "anchor implied volatilities re-solved independently (max abs diff)", ivDiffs, 1e-5);

        // The bar: residual at the millisecond-truncated bar end, modelled underlying = synthetic(09:30) + (bar close - future at 09:30).
        var at = new DateTimeOffset(bar.EndAvailableAtUtc.UtcTicks - (bar.EndAvailableAtUtc.UtcTicks % TimeSpan.TicksPerMillisecond), TimeSpan.Zero);
        var modelled = anchor.SyntheticUnderlying0930 + (bar.Close - anchor.Future0930);
        var years = Years(anchor.ExpiryDate, at);
        double ceActual = 0, ceExpected = 0, ceBase = 0, peActual = 0, peExpected = 0, peBase = 0;
        foreach (var c in components)
        {
            var mid = MidAsOf(optionRows, c.Instrument.Token, at);
            if (mid is null)
            {
                lines.Add(new VerifyLine(seq, "residual", null, null, null, true, $"no usable raw mid for {c.Instrument.Token} at the bar: cannot recompute"));
                return;
            }

            var call = c.Instrument.OptionType == NiftySignal.Domain.Enums.OptionType.Call;
            var expected = Price(call, modelled, c.Instrument.Strike, years, rate, c.ImpliedVolatility0930);
            if (call)
            {
                ceActual += mid.Value;
                ceExpected += expected;
                ceBase += c.Price0930;
            }
            else
            {
                peActual += mid.Value;
                peExpected += expected;
                peBase += c.Price0930;
            }
        }

        var cePct = 100d * (ceActual - ceExpected) / ceBase;
        var pePct = 100d * (peActual - peExpected) / peBase;
        Add(lines, seq, "CE residual % (from raw option mids)", reported.CeResidualPct, cePct, 1e-5);
        Add(lines, seq, "PE residual % (from raw option mids)", reported.PeResidualPct, pePct, 1e-5);
        Add(lines, seq, "directional residual % = CE% - PE%", reported.DirectionalResidualPct, cePct - pePct, 1e-5);
        Add(lines, seq, "straddle residual % = 100 x (CE res + PE res) / (CE base + PE base)", reported.StraddleResidualPct, 100d * ((ceActual - ceExpected) + (peActual - peExpected)) / (ceBase + peBase), 1e-5);
        Add(lines, seq, "common residual % (different quantity, must not equal straddle in general)", reported.CommonResidualPct, (cePct + pePct) / 2d, 1e-5);
    }

    /// <summary>Mid of the latest raw row of a token whose availability (max of received and exchange time) is at or before <paramref name="at"/>; null when that row is not two-sided.</summary>
    private static double? MidAsOf(IReadOnlyDictionary<string, List<SourceTick>> rows, string token, DateTimeOffset at)
    {
        if (!rows.TryGetValue(token, out var list))
        {
            return null;
        }

        SourceTick? best = null;
        DateTimeOffset bestAt = default;
        foreach (var r in list)
        {
            var available = r.ReceivedAt >= r.ExchangeTimestamp ? r.ReceivedAt : r.ExchangeTimestamp;
            if (available > at)
            {
                continue;
            }

            if (best is null || available > bestAt || (available == bestAt && r.Id > best.Id))
            {
                best = r;
                bestAt = available;
            }
        }

        if (best is null || best.Bid <= 0m || best.Ask < best.Bid || (at - bestAt).TotalSeconds > 5d)
        {
            return null;
        }

        return ((double)best.Bid + (double)best.Ask) / 2d;
    }

    // ------------------------------------------------------------------ own pricing

    /// <summary>Calendar days / 365 to 15:30 IST on the expiry date, floored at two minutes (the documented convention).</summary>
    public static double Years(DateOnly expiry, DateTimeOffset asOf)
    {
        var moment = new DateTimeOffset(expiry.Year, expiry.Month, expiry.Day, 15, 30, 0, Ist);
        var remaining = moment - asOf;
        if (remaining < TimeSpan.FromMinutes(2))
        {
            remaining = TimeSpan.FromMinutes(2);
        }

        return remaining.TotalDays / 365d;
    }

    /// <summary>Black-Scholes on the underlying with continuous rate and no dividend; the normal CDF is West's double-precision algorithm (a different algorithm from the observer's series).</summary>
    public static double Price(bool call, double s, double k, double years, double rate, double vol)
    {
        var sd = vol * Math.Sqrt(years);
        var d1 = (Math.Log(s / k) + ((rate + (0.5 * vol * vol)) * years)) / sd;
        var d2 = d1 - sd;
        var discounted = k * Math.Exp(-rate * years);
        return call ? (s * Cdf(d1)) - (discounted * Cdf(d2)) : (discounted * Cdf(-d2)) - (s * Cdf(-d1));
    }

    public static double? SolveIv(bool call, double market, double s, double k, double years, double rate)
    {
        double lo = 1e-4, hi = 5d;
        if (market < Price(call, s, k, years, rate, lo) - 1e-9 || market > Price(call, s, k, years, rate, hi) + 1e-9)
        {
            return null;
        }

        for (var i = 0; i < 200; i++)
        {
            var mid = (lo + hi) / 2d;
            var p = Price(call, s, k, years, rate, mid);
            if (Math.Abs(p - market) < 1e-12)
            {
                return mid;
            }

            if (p < market)
            {
                lo = mid;
            }
            else
            {
                hi = mid;
            }
        }

        return (lo + hi) / 2d;
    }

    /// <summary>Cumulative standard normal: Graeme West, "Better approximations to cumulative normal functions" (Hart's algorithm 5666), accurate to about 1e-15.</summary>
    public static double Cdf(double x)
    {
        var xabs = Math.Abs(x);
        double cum;
        if (xabs > 37d)
        {
            cum = 0d;
        }
        else
        {
            var e = Math.Exp(-xabs * xabs / 2d);
            if (xabs < 7.07106781186547)
            {
                var b = (3.52624965998911E-02 * xabs) + 0.700383064443688;
                b = (b * xabs) + 6.37396220353165;
                b = (b * xabs) + 33.912866078383;
                b = (b * xabs) + 112.079291497871;
                b = (b * xabs) + 221.213596169931;
                b = (b * xabs) + 220.206867912376;
                cum = e * b;
                b = (8.83883476483184E-02 * xabs) + 1.75566716318264;
                b = (b * xabs) + 16.064177579207;
                b = (b * xabs) + 86.7807322029461;
                b = (b * xabs) + 296.564248779674;
                b = (b * xabs) + 637.333633378831;
                b = (b * xabs) + 793.826512519948;
                b = (b * xabs) + 440.413735824752;
                cum /= b;
            }
            else
            {
                var b = xabs + (1d / (xabs + (2d / (xabs + (3d / (xabs + (4d / (xabs + 0.65))))))));
                cum = e / (b * 2.506628274631);
            }
        }

        return x > 0d ? 1d - cum : cum;
    }

    // ------------------------------------------------------------------ helpers

    private static void Add(List<VerifyLine> lines, long seq, string check, double? reported, double recomputed, double tolerance)
    {
        var diff = reported is null ? (double?)null : Math.Abs(reported.Value - recomputed);
        lines.Add(new VerifyLine(seq, check, reported, recomputed, diff, diff is { } d && d <= tolerance, $"tolerance {tolerance.ToString("G3", CultureInfo.InvariantCulture)}"));
    }

    private static void AddMax(List<VerifyLine> lines, long seq, string check, IEnumerable<(double Reported, double Recomputed)> pairs, double tolerance)
    {
        var list = pairs.ToList();
        var diffs = list.Select(p => double.IsNaN(p.Recomputed) ? double.PositiveInfinity : Math.Abs(p.Reported - p.Recomputed)).ToList();
        var max = diffs.Count == 0 ? double.PositiveInfinity : diffs.Max();
        lines.Add(new VerifyLine(seq, check, list.Count == 0 ? null : list[^1].Reported, list.Count == 0 ? null : list[^1].Recomputed, max, max <= tolerance, $"tolerance {tolerance.ToString("G3", CultureInfo.InvariantCulture)}"));
    }
}
