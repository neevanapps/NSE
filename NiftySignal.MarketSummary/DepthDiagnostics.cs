namespace NiftySignal.MarketSummary;

/// <summary>The depth families of the summary grids; each has its own eligibility rule (see <see cref="DepthSummaryCalculator"/>).</summary>
public enum DepthFamily { DepthL5, Ofi5, MicroDev5 }

/// <summary>Why a completed bar of one instrument gave no evidence for a family. Only diagnosis: none of these changes a value or the coverage policy.</summary>
public static class DepthCause
{
    public const string NotStored = "no sidecar row stored";
    public const string Withheld = "row withheld";                       // followed by the verification reason
    public const string Inconsistent = "row counts eligible events but its sums are missing, negative or not finite (calculation / persistence defect)";
    public const string InvalidBooks = "only invalid or incoherent order books";
    public const string FeedGap = "feed gap";
    public const string NoFiveLevels = "feed carried no five-level depth";
    public const string UnchangedOnly = "no new distinct depth event (only repeats of the held book)";
    public const string NoMessage = "no depth message in the bar";
    public const string NoEligible = "books received but none eligible (zero notional / quantity)";
    public const string NoTransition = "no valid Top-5 transition";

    /// <summary>Why a STORED row does not qualify for Depth L5 / MicroDev5. First matching cause, most severe first.</summary>
    public static string Of(DepthBar b, DepthFamily family)
    {
        var events = family == DepthFamily.MicroDev5 ? b.MicroDev5Events : b.DepthEvents;
        if (events > 0) return Inconsistent;
        if (b.InvalidSnapshots > 0) return InvalidBooks;
        if (b.FeedGaps > 0) return FeedGap;
        if (b.NoDepthEvents > 0) return NoFiveLevels;
        if (b.SnapshotEvents > 0) return NoEligible;
        return b.RepeatsIgnored > 0 ? UnchangedOnly : NoMessage;
    }
}

/// <summary>One cause and the bars it applies to.</summary>
public sealed record DepthCauseBars(string Cause, IReadOnlyList<int> Bars)
{
    public override string ToString() =>
        $"{Cause}: {Bars.Count} bar{(Bars.Count == 1 ? "" : "s")} ({string.Join(", ", Bars.Take(5))}{(Bars.Count > 5 ? ", …" : "")})";
}

/// <summary>One basket contract that did NOT contribute to one depth family of one window, with everything needed to trace it back to its rows and ticks.</summary>
public sealed record DepthContractIssue(
    DepthFamily Family, string Contract, string? Token, bool IsCall, int ExpectedBars, int SidecarBars, int QualifyingBars, int Events, IReadOnlyList<DepthCauseBars> Causes)
{
    public override string ToString() =>
        Token is null
            ? $"{Contract}: contract not resolved in the frozen universe"
            : $"{Contract} [{Token}]: {QualifyingBars}/{ExpectedBars} bars qualify, {SidecarBars} with a sidecar row, {Events} events; {(Causes.Count == 0 ? "no per-bar cause" : string.Join("; ", Causes))}";
}

/// <summary>Collects causes per bar for one instrument and family.</summary>
sealed class DepthCauseCollector
{
    readonly List<(string Cause, int Bar)> _items = [];

    public void Add(string cause, int bar) => _items.Add((cause, bar));

    public IReadOnlyList<DepthCauseBars> Build() => _items.GroupBy(x => x.Cause, StringComparer.Ordinal)
        .Select(g => new DepthCauseBars(g.Key, g.Select(x => x.Bar).ToList()))
        .OrderByDescending(x => x.Bars.Count).ThenBy(x => x.Cause, StringComparer.Ordinal).ToList();
}
