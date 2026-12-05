using NiftySignal.AdaptiveObserver;

namespace ResearchDatasetExport;

/// <summary>One bar of the independent allocation of the futures trade tape to Q-sized containers (no code shared with <see cref="ExactAdaptiveFuturesBarBuilder"/>).</summary>
public sealed class AllocBar
{
    public long Volume;
    public int Updates;
    public double Open, High, Low, Close, PriceVolume;
    public long StrictBuy, StrictSell, StrictUnknown, EnrichedBuy, EnrichedSell, EnrichedUnknown;
    public long FirstId, LastId;
    public DateTimeOffset Start, End;
}

public static class Tape
{
    /// <summary>
    /// Allocates the cleaned, classified futures tape with availability at/after <paramref name="open"/> to containers of exactly <paramref name="q"/>. The first tick only opens the interval
    /// (it carries no traded quantity, like the observer's enricher). Returns the full containers, the unfinished remainder (null when empty) and the accepted tape volume.
    /// </summary>
    public static (List<AllocBar> Full, AllocBar? Partial, long AcceptedTape, DateTimeOffset IntervalStart, DateTimeOffset LastTapeAt) Allocate(Series fut, DateTimeOffset open, long q)
    {
        var full = new List<AllocBar>();
        AllocBar? cur = null;
        var started = false;
        var intervalStart = open;
        long accepted = 0;
        var lastAt = open;
        foreach (var t in fut.Ticks.Where(x => x.At >= open))
        {
            lastAt = t.At;
            if (!started)
            {
                started = true;
                intervalStart = t.At;
                continue;
            }

            if (t.TradeVol <= 0)
            {
                continue;
            }

            accepted += t.TradeVol;
            var remaining = t.TradeVol;
            while (remaining > 0)
            {
                cur ??= new AllocBar { Start = intervalStart };
                var chunk = Math.Min(q - cur.Volume, remaining);
                if (cur.Updates == 0)
                {
                    cur.Open = cur.High = cur.Low = t.Last;
                    cur.FirstId = t.Id;
                }
                else
                {
                    cur.High = Math.Max(cur.High, t.Last);
                    cur.Low = Math.Min(cur.Low, t.Last);
                }

                cur.Close = t.Last;
                cur.LastId = t.Id;
                cur.Volume += chunk;
                cur.Updates++;
                cur.PriceVolume += t.Last * chunk;
                switch (t.Strict)
                {
                    case ObserverTradeSide.Buy: cur.StrictBuy += chunk; break;
                    case ObserverTradeSide.Sell: cur.StrictSell += chunk; break;
                    default: cur.StrictUnknown += chunk; break;
                }

                switch (t.Enriched)
                {
                    case ObserverTradeSide.Buy: cur.EnrichedBuy += chunk; break;
                    case ObserverTradeSide.Sell: cur.EnrichedSell += chunk; break;
                    default: cur.EnrichedUnknown += chunk; break;
                }

                remaining -= chunk;
                if (cur.Volume == q)
                {
                    cur.End = t.At;
                    full.Add(cur);
                    intervalStart = t.At;
                    cur = null;
                }
            }
        }

        return (full, cur, accepted, intervalStart, lastAt);
    }
}
