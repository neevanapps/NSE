using System.Globalization;
using System.Text;
using NiftySignal.AdaptiveObserver;

namespace ResearchDatasetExport;

/// <summary>One exported wide-CSV column together with everything the metric dictionary says about it. The CSV, the dictionary and the coverage report are all generated from this list, so they cannot drift apart.</summary>
public sealed class Col
{
    public required string Name { get; init; }

    /// <summary>futures-bar | futures-rolling | futures-microstructure | futures-basis | options-band | options-band-relative | residual-fixed-0930 | options-centre-contract | observer-universe | baskets | context-flags | day-to-date</summary>
    public required string Family { get; init; }

    /// <summary>existing (production value as persisted/computed) | existing-on-read (dashboard-derived) | derived-new (day-to-date or basket context added for this export) | context</summary>
    public required string Kind { get; init; }

    /// <summary>current-bar | rolling-10-bars | bar-end-snapshot | since-anchor-0930 | session-expanding | since0930-expanding | identity | flag</summary>
    public required string Scope { get; init; }

    public required string Definition { get; init; }

    public string Units { get; init; } = "";

    public string Window { get; init; } = "";

    public string Identity { get; init; } = "";

    public string Weighting { get; init; } = "n/a";

    public string Missing { get; init; } = "empty cell = unavailable (never zero)";

    public required string Source { get; init; }

    /// <summary>Persisted dashboard row property(ies) this column carries, as Class.Property (used by the coverage report; may list several).</summary>
    public string SourceProperties { get; init; } = "";

    /// <summary>How a day-to-date aggregate of THIS metric is provided or why none is meaningful.</summary>
    public string DayTreatment { get; init; } = "";

    public required Func<BarCtx, object?> Get { get; init; }
}

/// <summary>Everything known at one completed bar (and nothing later).</summary>
public sealed class BarCtx
{
    public required int Index { get; init; }

    public required AdaptiveCompletedBarPackage Pkg { get; init; }

    public required BarRec Rec { get; init; }

    public required SessionFreeze Freeze { get; init; }

    public BarCtx? Prev { get; init; }

    public ExactAdaptiveBar Bar => Pkg.FutureBar;

    public AdaptiveRollingState? Roll => Pkg.FlowState.Rolling;

    public AdaptiveFlowState Flow => Pkg.FlowState;

    public OptionBandBarResult Band => Pkg.OptionBand;

    public FuturesMicrostructureBar? Micro => Pkg.Microstructure;

    public OptionsSupplementalBar? Supp => Pkg.OptionsSupplemental;

    public FuturesBasisBar? Basis => Pkg.Basis;

    public Dictionary<string, object?> Day { get; } = new(StringComparer.Ordinal);

    public Dictionary<string, object?> Extra { get; } = new(StringComparer.Ordinal);

    public string BarId => "b" + Bar.BarSeq.ToString(CultureInfo.InvariantCulture);
}

public static class Fmt
{
    public static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    public static string Cell(object? v)
    {
        switch (v)
        {
            case null:
                return "";
            case string s:
                return Csv(s);
            case bool b:
                return b ? "true" : "false";
            case double d:
                return double.IsFinite(d) ? d.ToString("R", CultureInfo.InvariantCulture) : "";
            case float f:
                return float.IsFinite(f) ? f.ToString("R", CultureInfo.InvariantCulture) : "";
            case long or int or short or byte or uint or ulong or decimal:
                return Convert.ToString(v, CultureInfo.InvariantCulture)!;
            case DateTimeOffset t:
                return t.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffffK", CultureInfo.InvariantCulture);
            case DateOnly d2:
                return d2.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            case Enum e:
                return e.ToString();
            default:
                return Csv(Convert.ToString(v, CultureInfo.InvariantCulture) ?? "");
        }
    }

    public static string Ist8601(DateTimeOffset t) => t.ToOffset(Ist).ToString("yyyy-MM-dd'T'HH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture);

    public static string Utc8601(DateTimeOffset t) => t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    public static string Csv(string s)
        => s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 ? "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : s;

    public static string Join(IEnumerable<object?> cells) => string.Join(',', cells.Select(Cell));
}

public sealed class CsvTable
{
    public required IReadOnlyList<string> Header { get; init; }

    public List<string[]> Rows { get; } = new();

    public string ToCsv()
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(',', Header.Select(Fmt.Csv))).Append('\n');
        foreach (var r in Rows)
        {
            sb.Append(string.Join(',', r)).Append('\n');
        }

        return sb.ToString();
    }
}

public readonly record struct TickRec(DateTimeOffset At, long Id, double Last, double Bid, double Ask, long BidQty, long AskQty, long? Oi, long TradeVol, ObserverTradeSide Strict, ObserverTradeSide Enriched, DateTimeOffset Exch = default, DateTimeOffset Recv = default, long CumVolume = 0)
{
    /// <summary>Book state of this tick as recorded (a bad book is described, never repaired).</summary>
    public string BookState => Bid <= 0d && Ask <= 0d ? "empty" : Bid <= 0d ? "one_sided_ask" : Ask <= 0d ? "one_sided_bid" : Ask < Bid ? "crossed" : Ask == Bid ? "locked" : "two_sided";

    public bool TwoSided => Bid > 0d && Ask >= Bid;

    public double? Mid => TwoSided ? (Bid + Ask) / 2d : null;
}

/// <summary>All cleaned ticks of one instrument in (availability, id) order, with the production trade classification attached to each tick.</summary>
public sealed class Series
{
    public List<TickRec> Ticks { get; } = new();

    /// <summary>Cumulative traded volume AFTER each tick (cum[i] = sum of TradeVol[0..i]).</summary>
    public long[] Cum { get; private set; } = Array.Empty<long>();

    public void Finish()
    {
        Cum = new long[Ticks.Count];
        long run = 0;
        for (var i = 0; i < Ticks.Count; i++)
        {
            run += Ticks[i].TradeVol;
            Cum[i] = run;
        }
    }

    /// <summary>Index of the last tick with At &lt;= t, or -1.</summary>
    public int LastAtOrBefore(DateTimeOffset t)
    {
        int lo = 0, hi = Ticks.Count - 1, ans = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Ticks[mid].At <= t)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return ans;
    }

    /// <summary>Index of the last tick with At &lt; t, or -1.</summary>
    public int LastBefore(DateTimeOffset t)
    {
        int lo = 0, hi = Ticks.Count - 1, ans = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            if (Ticks[mid].At < t)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return ans;
    }

    public long CumAtOrBefore(DateTimeOffset t)
    {
        var i = LastAtOrBefore(t);
        return i < 0 ? 0 : Cum[i];
    }

    public long CumBefore(DateTimeOffset t)
    {
        var i = LastBefore(t);
        return i < 0 ? 0 : Cum[i];
    }

    /// <summary>Latest open-interest observation at or before t: (value, observation time).</summary>
    public (long Oi, DateTimeOffset At)? OiAtOrBefore(DateTimeOffset t)
    {
        for (var i = LastAtOrBefore(t); i >= 0; i--)
        {
            if (Ticks[i].Oi is { } oi)
            {
                return (oi, Ticks[i].At);
            }
        }

        return null;
    }
}

