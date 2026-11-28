using Microsoft.Extensions.Logging;
using NiftySignal.Dashboard.Services;
using NiftySignal.MarketSummary;

namespace NiftySignal.Tests.MarketSummary;

/// <summary>Every unavailable Depth L5 / OFI5 / MicroDev5 cell states why; the log records appearance and material change only. The coverage policy itself is unchanged.</summary>
public class DepthDiagnosticsTests
{
    static readonly Basket TheBasket = BasketResolver.Resolve(new DateOnly(2026, 11, 26), 26_000,
        Enumerable.Range(0, 11).Select(i => 25_750d + i * 50).Select(x => new ListedStrike(x, $"CE{x:0}", $"PE{x:0}")).ToList());

    static DepthBar Good(int bar) => new(bar, 300, 100, 1, 0.05, 0.2, 1, 30, 100, SnapshotEvents: 1);

    static IEnumerable<(string, DepthBar)> AllGood(int bars, Func<string, int, bool>? skip = null) =>
        from c in TheBasket.Contracts from b in Enumerable.Range(1, bars) where skip is null || !skip(c.Token!, b) select (c.Token!, Good(b));

    static DepthDirectionWindow Window(DepthHistory history, int end, string name) =>
        DepthSummaryCalculator.Direction(TheBasket, GridKind.Total, history, end).Single(w => w.Window.Name == name);

    public static TheoryData<DepthBar, string> Causes => new()
    {
        { new DepthBar(3, null, null, 0, SnapshotEvents: 4, InvalidSnapshots: 4), DepthCause.InvalidBooks },
        { new DepthBar(3, null, null, 0, FeedGaps: 1), DepthCause.FeedGap },
        { new DepthBar(3, null, null, 0, NoDepthEvents: 2), DepthCause.NoFiveLevels },
        { new DepthBar(3, null, null, 0, RepeatsIgnored: 7), DepthCause.UnchangedOnly },
        { new DepthBar(3, null, null, 0), DepthCause.NoMessage },
        { new DepthBar(3, null, null, 0, SnapshotEvents: 1), DepthCause.NoEligible },
        { new DepthBar(3, null, null, 2, SnapshotEvents: 2), DepthCause.Inconsistent },
    };

    [Theory]
    [MemberData(nameof(Causes))]
    public void ARowWithoutDepthEvidence_IsExplainedByItsCause(DepthBar bad, string cause)
    {
        // every CE contract has the same bad bar 3, so the CE side has no qualifying contract
        var history = new DepthHistory(AllGood(5).Select(x => x.Item1.StartsWith("CE") && x.Item2.BarSeq == 3 ? (x.Item1, bad) : x));
        var w = Window(history, 5, "5 Bars");
        Assert.Null(w.Direction.Raw);
        var reason = w.Unavailable(DepthFamily.DepthL5)!;
        Assert.Contains("CE 0/5, PE 5/5", reason);
        Assert.Contains($"{cause}: 1 bar (3)", reason);
        Assert.Contains("[CE26000]: 4/5 bars qualify, 5 with a sidecar row", reason);
    }

    [Fact]
    public void MissingRows_AndWithheldRows_AreDistinguished()
    {
        var history = new DepthHistory(AllGood(5, (t, b) => t.StartsWith("PE") && b is 2 or 4),
            TheBasket.Contracts.Where(c => !c.IsCall).Select(c => (c.Token!, 4, "marked unverified")));
        var reason = Window(history, 5, "5 Bars").Unavailable(DepthFamily.Ofi5)!;
        Assert.Contains($"{DepthCause.NotStored}: 1 bar (2)", reason);
        Assert.Contains($"{DepthCause.Withheld}: marked unverified: 1 bar (4)", reason);
    }

    [Fact]
    public void InsufficientHistory_UnresolvedContracts_AndAGenuineZero()
    {
        var w = Window(new DepthHistory(AllGood(7)), 7, "10 Bars");
        Assert.Equal("insufficient completed bars: the window needs 10, the session has 7", w.Unavailable(DepthFamily.DepthL5));

        var short_ = BasketResolver.Resolve(new DateOnly(2026, 11, 26), 26_000, [new ListedStrike(26_000, "CE26000", "PE26000"), new ListedStrike(26_050, "CE26050", "PE26050")]);
        var none = DepthSummaryCalculator.Direction(short_, GridKind.Total, new DepthHistory([]), 5).First();
        Assert.Contains("contract not resolved in the frozen universe", none.Unavailable(DepthFamily.DepthL5));

        // equal bid and ask: the value is a genuine 0, so there is no unavailability reason
        var flat = new DepthHistory(AllGood(5).Select(x => (x.Item1, x.Item2 with { BidNotionalSum = 100, AskNotionalSum = 100 })));
        var z = Window(flat, 5, "5 Bars");
        Assert.Equal(0d, z.Direction.Raw);
        Assert.Null(z.Unavailable(DepthFamily.DepthL5));
        Assert.Empty(z.IssuesOf(DepthFamily.DepthL5));
    }

    [Fact]
    public void PartialButAvailable_NamesTheExcludedContract_AndPolicyIsUnchanged()
    {
        var w = Window(new DepthHistory(AllGood(5).Select(x => x.Item1 == "CE26000" && x.Item2.BarSeq == 5 ? (x.Item1, new DepthBar(5, null, null, 0, RepeatsIgnored: 1)) : x)), 5, "5 Bars");
        Assert.NotNull(w.Direction.Raw);
        Assert.Equal((4, 5), (w.CeContracts, w.PeContracts));          // one event-less bar still removes the contract from Depth L5 (existing rule)
        Assert.Equal("CE26000", Assert.Single(w.IssuesOf(DepthFamily.DepthL5)).Token);
        Assert.Empty(w.IssuesOf(DepthFamily.Ofi5));                    // OFI5 keeps its own rule: the row exists and other bars have transitions
    }

    [Fact]
    public void Futures_UnavailableCellSaysWhy()
    {
        var rows = DepthSummaryCalculator.Futures(new Dictionary<int, DepthBar>(), 5, new Dictionary<int, string> { [2] = "marked unverified" });
        var five = rows.Single(w => w.Window.Name == "5 Bars");
        var reason = five.Unavailable(DepthFamily.DepthL5)!;
        Assert.Contains($"{DepthCause.NotStored}: 4 bars (1, 3, 4, 5)", reason);
        Assert.Contains($"{DepthCause.Withheld}: marked unverified: 1 bar (2)", reason);
        Assert.Contains("needs 10", rows.Single(w => w.Window.Name == "10 Bars").Unavailable(DepthFamily.MicroDev5));
    }

    sealed class Sink : ILogger
    {
        public readonly List<(LogLevel Level, string Text)> Entries = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }

    static MarketSummaryView View(int end, DepthHistory history) => new(end, TheBasket, [], [], null, [])
    {
        TotalDepth = DepthSummaryCalculator.Direction(TheBasket, GridKind.Total, history, end),
    };

    static readonly Dictionary<int, DateTimeOffset> Times = Enumerable.Range(1, 12).ToDictionary(i => i, i => new DateTimeOffset(2026, 11, 23, 4, i, 0, TimeSpan.Zero));

    [Fact]
    public void Log_RecordsAppearanceChangeAndRecovery_NotRepetition_AndIgnoresHistoricalViews()
    {
        var sink = new Sink();
        var log = new DepthDiagnosticsLog(sink);
        var noCe = new DepthHistory(AllGood(12, (t, b) => t.StartsWith("CE")));

        log.Observe(1, View(6, noCe), Times, Times);
        var first = sink.Entries.Count;
        Assert.True(first > 0);
        Assert.All(sink.Entries, e => Assert.Equal(LogLevel.Warning, e.Level));
        Assert.Contains(sink.Entries, e => e.Text.Contains("appeared") && e.Text.Contains("session=1, bar=6, grid=total-atm, window=5 Bars, family=DepthL5, bars=2-6") && e.Text.Contains("CE 0/5 PE 5/5") && e.Text.Contains("[CE26000]"));
        Assert.DoesNotContain(sink.Entries, e => e.Text.Contains("window=10 Bars"));        // insufficient history is not logged

        log.Observe(1, View(7, noCe), Times, Times);                                      // only bar numbers moved
        log.Observe(1, View(5, noCe), Times, Times);                                      // a historical view
        Assert.Equal(first, sink.Entries.Count);

        log.Observe(1, View(12, new DepthHistory(AllGood(12))), Times, Times);            // evidence is back
        Assert.Contains(sink.Entries.Skip(first), e => e.Level == LogLevel.Information && e.Text.Contains("available again") && e.Text.Contains("window=5 Bars"));
    }
}
