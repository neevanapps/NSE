using NiftySignal.AdaptiveObserver;

namespace ResearchDatasetExport;

/// <summary>
/// derived-new five-level depth features. Books come from the frozen raw rows (all five levels as recorded); only rows that carry a depth snapshot are book states, and a repeated identical
/// 5-level book is collapsed (it is not new evidence), the same convention as <see cref="FuturesMicrostructureTracker"/>. Nothing here repairs, interpolates or substitutes a book.
/// </summary>
public static class Depth
{
    public static (long Bid, long Ask) Cumulative(Book b, int levels)
    {
        long bid = 0, ask = 0;
        for (var i = 1; i <= levels; i++)
        {
            bid += b.BidQty(i);
            ask += b.AskQty(i);
        }

        return (bid, ask);
    }

    /// <summary>(bid - ask) / (bid + ask) of the cumulative quantity over the first <paramref name="levels"/> levels; null when the total is not positive.</summary>
    public static double? Imbalance(Book b, int levels)
    {
        var (bid, ask) = Cumulative(b, levels);
        return bid + ask > 0 ? (double)(bid - ask) / (bid + ask) : null;
    }

    /// <summary>A structurally usable book: positive, uncrossed best prices and a positive five-level quantity (the same validity idea as the level-1 tracker).</summary>
    public static bool Usable(Book b)
    {
        var (bid, ask) = Cumulative(b, 5);
        return b.BidPrice(1) > 0d && b.AskPrice(1) > 0d && b.AskPrice(1) >= b.BidPrice(1) && bid + ask > 0;
    }

    /// <summary>Index of the last element whose (AvailableAt, Id) is &lt;= the key, or -1. The list is sorted by (AvailableAt, Id).</summary>
    public static int LastAtOrBefore(IReadOnlyList<RawTick> rows, DateTimeOffset at, long maxIdAtInstant = long.MaxValue)
    {
        int lo = 0, hi = rows.Count - 1, ans = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >>> 1;
            var r = rows[mid];
            var ok = r.AvailableAt < at || (r.AvailableAt == at && r.Id <= maxIdAtInstant);
            if (ok)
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

    /// <summary>The last row at/before the key that carries a depth snapshot.</summary>
    public static RawTick? LastBook(IReadOnlyList<RawTick> rows, DateTimeOffset at, long maxIdAtInstant = long.MaxValue)
    {
        for (var i = LastAtOrBefore(rows, at, maxIdAtInstant); i >= 0; i--)
        {
            if (rows[i].Depth is not null)
            {
                return rows[i];
            }
        }

        return null;
    }
}

/// <summary>Futures depth of one completed bar: bar-end snapshot and the time-weighted 5-level imbalance over (start, end].</summary>
public sealed record FuturesDepthBar(
    long?[] CumBid, long?[] CumAsk, double?[] ImbalanceEnd, double? Imbalance5TimeWeighted, double Imbalance5UsableSeconds, double? BookAgeEndSeconds, int BookStates)
{
    public static readonly int[] Levels = [1, 3, 5];
}

public static class FuturesDepth
{
    /// <summary>
    /// Book states at/before the bar's closing source tick (an event that shares the availability instant but follows the closing tick in Id order is not yet observable at the close, exactly like the
    /// level-1 tracker). Reference state = the last book at/before the bar start; weighting = seconds each unique book was in force inside the bar.
    /// </summary>
    public static FuturesDepthBar Compute(IReadOnlyList<RawTick> futureRows, ExactAdaptiveBar bar)
    {
        var close = Depth.LastBook(futureRows, bar.EndAvailableAtUtc, bar.LastSourceTickId);
        var cumBid = new long?[5];
        var cumAsk = new long?[5];
        var imbalance = new double?[3];
        if (close?.Depth is { } d)
        {
            for (var l = 1; l <= 5; l++)
            {
                var (b, a) = Depth.Cumulative(d, l);
                cumBid[l - 1] = b;
                cumAsk[l - 1] = a;
            }

            for (var k = 0; k < 3; k++)
            {
                imbalance[k] = Depth.Imbalance(d, FuturesDepthBar.Levels[k]);
            }
        }

        // time-weighted 5-level imbalance
        var startIx = Depth.LastAtOrBefore(futureRows, bar.StartAvailableAtUtc);
        var endIx = Depth.LastAtOrBefore(futureRows, bar.EndAvailableAtUtc, bar.LastSourceTickId);
        Book? current = null;
        for (var i = startIx; i >= 0; i--)
        {
            if (futureRows[i].Depth is { } cb)
            {
                current = cb;
                break;
            }
        }

        var cursor = bar.StartAvailableAtUtc;
        double weighted = 0d, usable = 0d;
        var states = 0;
        void Account(Book? book, DateTimeOffset from, DateTimeOffset to)
        {
            var s = (to - from).TotalSeconds;
            if (s <= 0d || book is null || !Depth.Usable(book))
            {
                return;
            }

            if (Depth.Imbalance(book, 5) is { } v)
            {
                weighted += v * s;
                usable += s;
            }
        }

        for (var i = startIx + 1; i <= endIx; i++)
        {
            var r = futureRows[i];
            if (r.Depth is not { } next || (current is not null && current.SameBook(next)))
            {
                continue;
            }

            Account(current, cursor, r.AvailableAt);
            current = next;
            cursor = r.AvailableAt;
            states++;
        }

        Account(current, cursor, bar.EndAvailableAtUtc);
        return new FuturesDepthBar(cumBid, cumAsk, imbalance, usable > 0d ? weighted / usable : null, usable, close is null ? null : (bar.EndAvailableAtUtc - close.AvailableAt).TotalSeconds, states);
    }
}

/// <summary>India VIX as of a bar: the last recorded VIX tick at/before the instant, with its age; change over the bar = end - start (both required).</summary>
public sealed record VixBar(double? End, double? AgeEndSeconds, double? Start, double? Change)
{
    public static VixBar Compute(IReadOnlyList<RawTick> vix, DateTimeOffset start, DateTimeOffset end)
    {
        (double Value, double Age)? At(DateTimeOffset t)
        {
            for (var i = Depth.LastAtOrBefore(vix, t); i >= 0; i--)
            {
                if (vix[i].LastPrice > 0d)
                {
                    return (vix[i].LastPrice, (t - vix[i].AvailableAt).TotalSeconds);
                }
            }

            return null;
        }

        var e = At(end);
        var s = At(start);
        return new VixBar(e?.Value, e?.Age, s?.Value, e is { } ev && s is { } sv ? ev.Value - sv.Value : null);
    }
}
