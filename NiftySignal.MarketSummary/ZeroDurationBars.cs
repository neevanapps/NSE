namespace NiftySignal.MarketSummary;

/// <summary>What the stored futures bar says about its own formation.</summary>
public sealed record BarFormation(int BarSeq, DateTimeOffset Start, DateTimeOffset End, double DurationSeconds, long FirstSourceTickId, long LastSourceTickId);

/// <summary>
/// A futures trade larger than the capacity left in a fixed-volume bar closes that bar and one or more further bars at the same instant. A follow-on bar covers no time, so no depth message can arrive in it.
/// Only a bar the stored rows PROVE to be such a follow-on is reported: zero duration, same end instant as the bar before it, and built from exactly the tick that closed the bar before it.
/// Anything else (a missing previous bar, a different tick, any elapsed time) is an ordinary bar and keeps the ordinary coverage rule.
/// </summary>
public static class ZeroDurationBars
{
    public static IReadOnlySet<int> Verified(IEnumerable<BarFormation> bars)
    {
        var bySeq = bars.ToDictionary(x => x.BarSeq);
        var verified = new HashSet<int>();
        foreach (var b in bySeq.Values)
        {
            if (b.DurationSeconds != 0d || b.Start != b.End || b.FirstSourceTickId <= 0 || b.FirstSourceTickId != b.LastSourceTickId) continue;
            if (bySeq.TryGetValue(b.BarSeq - 1, out var previous) && previous.End == b.End && previous.LastSourceTickId == b.FirstSourceTickId) verified.Add(b.BarSeq);
        }

        return verified;
    }
}
