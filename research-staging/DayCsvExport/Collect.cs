using NiftySignal.AdaptiveObserver;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Llm;

namespace DayCsvExport;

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

public sealed record BarItem(AdaptiveCompletedBarPackage Pkg, TranslatedBar Translated, BarRecordV2 Rec);

public sealed class Collected
{
    public required SessionFreeze Freeze { get; init; }

    public required TranslatorOptions Options { get; init; }

    public required List<BarItem> Bars { get; init; }

    public required Series Futures { get; init; }

    public required Dictionary<string, Series> OptionSeries { get; init; }

    public required long RowsFed { get; init; }

    public required TranslatorCounters Counters { get; init; }
}

public static class Collector
{
    /// <summary>
    /// One pass over the recorded rows: (1) the EXISTING trading adapter translator drives the EXISTING adaptive observer engine and its tap yields every completed-bar package;
    /// (2) an independent pass through the same tick normaliser and trade-flow enricher builds the per-instrument tick series used for sub-bar facts (the 09:30 split of the
    /// crossing bar, per-contract OHLC, open-interest baselines). Pure function of <paramref name="rows"/>.
    /// </summary>
    public static Collected Run(SessionFreeze freeze, TranslatorOptions options, IEnumerable<SourceTick> rows, long? stopAfterRows = null)
    {
        var translator = new AdaptiveEventTranslator(freeze, options);
        var packages = new List<AdaptiveCompletedBarPackage>();
        translator.PackageCompleted += packages.Add;
        var items = new List<BarItem>();
        BarRecordV2? previous = null;

        void Drain(IReadOnlyList<TranslatedGroup> groups)
        {
            foreach (var g in groups)
            {
                foreach (var b in g.Bars)
                {
                    var rec = BarRecordV2.From(b, previous?.EndTime);
                    items.Add(new BarItem(packages[items.Count], b, rec));
                    previous = rec;
                }
            }
        }

        var optionTokens = freeze.Options.Select(o => o.Token).ToHashSet(StringComparer.Ordinal);
        var normalizer = new AdaptiveIncrementalTickNormalizer();
        var perToken = new Dictionary<string, List<(CleanObserverTick Tick, DateTimeOffset Recv)>>(StringComparer.Ordinal);
        long fed = 0;
        var inPage = 0;
        foreach (var row in rows)
        {
            if (stopAfterRows is { } limit && fed >= limit)
            {
                break;
            }

            translator.Offer(row);
            fed++;
            if (row.Token == freeze.FutureToken || optionTokens.Contains(row.Token))
            {
                if (normalizer.Process(row.Token, row.ToRaw()) is { } clean)
                {
                    if (!perToken.TryGetValue(row.Token, out var list))
                    {
                        perToken[row.Token] = list = new List<(CleanObserverTick, DateTimeOffset)>();
                    }

                    list.Add((clean, row.ReceivedAt));
                }
            }

            if (++inPage >= 5_000)
            {
                Drain(translator.Release());
                inPage = 0;
            }
        }

        Drain(translator.Release());
        Drain(translator.Finish());

        Series Build(string token)
        {
            var s = new Series();
            if (perToken.TryGetValue(token, out var list))
            {
                var enricher = new AdaptiveTradeFlowEnricher();
                foreach (var (t, recv) in list.OrderBy(x => x.Tick.AvailableAt).ThenBy(x => x.Tick.Id))
                {
                    var e = enricher.Process(t);
                    s.Ticks.Add(new TickRec(t.AvailableAt, t.Id, t.Last, t.Bid, t.Ask, t.BidQty, t.AskQty, t.OpenInterest, e.TradeVolume, e.StrictSide, e.EnrichedSide, t.ExchangeTimestamp, recv, t.Volume));
                }
            }

            s.Finish();
            return s;
        }

        return new Collected
        {
            Freeze = freeze,
            Options = options,
            Bars = items,
            Futures = Build(freeze.FutureToken),
            OptionSeries = optionTokens.ToDictionary(t => t, Build, StringComparer.Ordinal),
            RowsFed = fed,
            Counters = translator.Counters,
        };
    }
}
