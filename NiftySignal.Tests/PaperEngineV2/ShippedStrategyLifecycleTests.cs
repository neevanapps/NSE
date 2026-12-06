using NiftySignal.PaperEngineV2.Core.Config;
using NiftySignal.PaperEngineV2.Core.Evaluation;
using NiftySignal.PaperEngineV2.Core.Frames;
using NiftySignal.PaperEngineV2.Core.Metrics;
using NiftySignal.PaperEngineV2.Execution;
using static NiftySignal.Tests.PaperEngineV2.FrameFixtures;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>
/// Partial exit, entry cut-off and terminal liquidation of the six enabled strategies, loaded unchanged from the shipped execution-service files (the replay of 2026-11-23 did not reach these paths).
/// Frames and quotes are synthetic: this proves the shipped rules, not behaviour on recorded market data.
/// </summary>
public class ShippedStrategyLifecycleTests
{
    static readonly string[] VoteIds =
    [
        "opt.total.price.dir:raw", "opt.total.enriched.dir:raw", "opt.total.oi.dir:raw", "opt.total.microdev_inv.dir:raw", "opt.total.ofi.dir:raw", "opt.total.activity.dir:raw",
    ];

    public static TheoryData<string> Enabled => new() { "TOTAL_ACTIVITY_5_10", "TOTAL_ACTIVITY_5_10_AVG5", "TOTAL_VOTE_5_OF_6", "TOTAL_VOTE_5_OF_6_AVG5", PriceFlowDeltaStrategyTests.Now, PriceFlowDeltaStrategyTests.Avg };

    static CompiledStrategy Shipped(string id)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "NiftySignal.slnx"))) d = d.Parent;
        var r = StrategyConfigParser.Parse(File.ReadAllText(Path.Combine(d!.FullName, "paper-engine-v2-strategies", "execution-service", id + ".json")));
        Assert.True(r.IsValid, string.Join("; ", r.Errors));
        return ObserverFreshnessCoordinatorTests.Standalone(CompiledStrategy.Compile(r.Config!));
    }

    sealed class Session
    {
        public PaperEngine Engine { get; }
        readonly bool _captures;
        MarketStateFrame? _previous;

        /// <summary>Twenty-five flat verified bars first: the shipped files require twenty completed bars.</summary>
        public Session(string id, TimeOnly? entryNotBefore = null)
        {
            _captures = id == PriceFlowDeltaStrategyTests.Avg;
            var options = entryNotBefore is null ? null : new ExecutionOptions(new TimeOnly(15, 35, 0), [ExecFixtures.Schedule(), ExecFixtures.OldSchedule()], new FixedLots(65), SessionTimes.Default with { EntryNotBefore = entryNotBefore });
            Engine = ExecFixtures.Engine([Shipped(id)], options);
            for (var seq = 1; seq <= 25; seq++) Bar(seq, 0);
            Assert.Empty(Of<EntryIntentCreated>());
            Assert.Empty(Of<EntryOrderPlaced>());
        }

        public void Bar(int seq, double direction)
        {
            var end = End(seq);
            var metrics = VoteIds.Select(v => new MetricValue(H(v), SummaryWindowId.W5, direction)).ToList();
            metrics.Add(new MetricValue(H("opt.total.activity.dir:raw"), SummaryWindowId.W10, direction));
            // the redesigned vote (Improvement Plan Item 3) also reads the 10-bar direction of its dual-window families, plus Delta Chg% and OFI5
            foreach (var family in new[] { "price", "enriched", "delta", "ofi5" })
            {
                metrics.Add(new MetricValue(H($"opt.total.{family}.dir:raw"), SummaryWindowId.W5, direction));
                metrics.Add(new MetricValue(H($"opt.total.{family}.dir:raw"), SummaryWindowId.W10, direction));
            }

            metrics.Add(new MetricValue(H("opt.total.coverage_full"), SummaryWindowId.W5, 1));
            metrics.Add(new MetricValue(H("opt.total.coverage_full"), SummaryWindowId.W10, 1));
            metrics.Add(new MetricValue(H("vix.fresh"), SummaryWindowId.W5, 1));
            metrics.AddRange(PriceFlowDeltaStrategyTests.Signals.Select(s => new MetricValue(H(s.Metric), s.Window, direction)));
            metrics.Add(new MetricValue(H("fut.coverage_full"), SummaryWindowId.W5, 1));
            metrics.Add(new MetricValue(H("fut.coverage_full"), SummaryWindowId.W10, 1));
            var quotes = ExecFixtures.Default.Select(q => new QuoteSnapshot(q.Token, q.Bid, q.Ask, q.Qty, q.Qty, end.AddMilliseconds(-q.AgeMs), 5_000 + seq)).ToList();
            var frame = MarketStateFrame.Create(Identity(1, seq, end), BasketId(), metrics.GroupBy(m => (m.Handle, m.Window)).Select(g => g.First()).ToList(), quotes, [], new VixAvailability(end.AddSeconds(-2), 2, "Fresh"));
            Engine.Step(ExecutionInput.FromFrame(frame, _previous, ExecFixtures.Allowed) with { Safety = SafetyState.Healthy, Averages = _captures ? [.. ExecFixtures.Default.Select(q => new ContractAverage(q.Token, 500, seq))] : [] });
            _previous = frame;
        }

        /// <summary>A quote update between bars. The averages are those of <paramref name="signalBar"/>, above every reference mid, so an Avg5 variant may enter.</summary>
        public void Tick(int bar, double seconds, int signalBar = 0, params ExecFixtures.Q[] quotes)
        {
            var now = End(bar).AddSeconds(seconds);
            var snapshots = quotes.Select((q, i) => new QuoteSnapshot(q.Token, q.Bid, q.Ask, q.Qty, q.Qty, now.AddMilliseconds(-q.AgeMs), 9_000 + i, (q.Bid + q.Ask) / 2d)).ToList();
            ContractAverage[] averages = signalBar == 0 ? [] : [.. ExecFixtures.Default.Select(q => new ContractAverage(q.Token, 500, signalBar))];
            Engine.Step(new ExecutionInput(now, Day, 1, snapshots, new VixReading(14, now.AddSeconds(-1)), averages, SafetyState.Healthy));
        }

        /// <summary>A call position opened on a signal at bar 26.</summary>
        public EntryFilled Open()
        {
            Bar(26, 2);
            for (var s = 1; s <= 3; s++) Tick(26, s, 26, [.. ExecFixtures.Default.Select(q => q with { AgeMs = 100 })]);
            return Assert.Single(Of<EntryFilled>());
        }

        public List<T> Of<T>() where T : PaperEvent => ExecFixtures.Of<T>(Engine);
        public PositionState State => Engine.Runtimes.Single().Positions().Single().State;
    }

    static ExecFixtures.Q Quote(string token, double bid) => new(token, bid, bid + 0.5, 100);

    [Theory]
    [MemberData(nameof(Enabled))]
    public void PartialExit_HalfAtTheFrozenTarget_OnALaterQuote_Once(string id)
    {
        var s = new Session(id);
        var entry = s.Open();
        Assert.Equal(130, entry.Quantity);                                                  // two lots
        var target = Assert.Single(s.Of<PartialTargetAssigned>());
        Assert.Equal((6, 20d, 65), (target.Dte, target.TargetPercent!.Value, target.Quantity));       // DTE 6, VIX 14 < 16
        var price = (double)target.TargetPrice!.Value;

        s.Tick(27, 1, quotes: Quote(entry.Token, price - 0.05));
        Assert.Empty(s.Of<PartialExitRequested>());
        s.Tick(27, 2, quotes: Quote(entry.Token, price + 1));
        Assert.Single(s.Of<PartialExitRequested>());
        Assert.Empty(s.Of<PartialExitFilled>());                                            // never the triggering quote
        s.Tick(27, 3, quotes: Quote(entry.Token, price + 2));
        s.Tick(27, 4, quotes: Quote(entry.Token, price + 5));

        var partial = Assert.Single(s.Of<PartialExitFilled>());
        Assert.Equal((65, 65), (partial.Quantity, partial.RemainingQuantity));
        Assert.Equal((decimal)(price + 2) - 0.1m, partial.FillPrice, 6);                    // bid less the shipped slippage
        Assert.Single(s.Of<PartialExitRequested>());
        Assert.Empty(s.Of<ExitFilled>());
    }

    /// <summary>The service may run from 09:25 while no entry is allowed before 09:30 IST (Execution:EntryNotBefore), although the strategy files allow entries from 09:20. Bar 26 ends 09:56 IST here: the gate is set just after it.</summary>
    [Theory]
    [MemberData(nameof(Enabled))]
    public void EntryNotBefore_ASignalBeforeTheGate_OpensNothing_AndTheSameSignalAfterItDoes(string id)
    {
        var s = new Session(id, new TimeOnly(9, 57));
        s.Bar(26, 2);                                                                       // 09:56:00 IST, before the gate
        for (var t = 1; t <= 3; t++) s.Tick(26, t, 26, [.. ExecFixtures.Default.Select(q => q with { AgeMs = 100 })]);
        Assert.Empty(s.Of<EntryOrderPlaced>());
        Assert.Empty(s.Of<EntryFilled>());
        s.Bar(28, 2);                                                                       // 09:58:00 IST, after the gate
        for (var t = 1; t <= 3; t++) s.Tick(28, t, 28, [.. ExecFixtures.Default.Select(q => q with { AgeMs = 100 })]);
        Assert.Single(s.Of<EntryFilled>());
    }

    [Theory]
    [MemberData(nameof(Enabled))]
    public void EntryCutoff_ASignalAt1500_OpensNothing(string id)
    {
        var s = new Session(id);
        s.Bar(330, 2);                                                                      // 15:00:00 IST
        s.Tick(330, 1, 330, Quote("CE26000", 125));
        s.Tick(330, 2, 330, Quote("CE26000", 125));
        Assert.Empty(s.Of<EntryOrderPlaced>());
        Assert.Empty(s.Of<EntryFilled>());
    }

    [Theory]
    [MemberData(nameof(Enabled))]
    public void EntryCutoff_AnEntryStillPendingAt1500_NeverFills(string id)
    {
        var s = new Session(id);
        s.Bar(329, 2);                                                                      // 14:59: no usable quote or average before the cut-off
        s.Tick(330, 0.5, 329, [.. ExecFixtures.Default.Select(q => q with { AgeMs = 100 })]);
        s.Tick(330, 1.5, 329, [.. ExecFixtures.Default.Select(q => q with { AgeMs = 100 })]);
        Assert.Empty(s.Of<EntryFilled>());
        Assert.False(s.Engine.Runtimes.Single().HasPendingEntry);
        Assert.Empty(s.Engine.Runtimes.Single().Positions());
    }

    [Theory]
    [MemberData(nameof(Enabled))]
    public void TerminalLiquidation_At1508_ClosesTheRemainderAfterAPartial(string id)
    {
        var s = new Session(id);
        var entry = s.Open();
        var price = (double)Assert.Single(s.Of<PartialTargetAssigned>()).TargetPrice!.Value;
        s.Tick(27, 1, quotes: Quote(entry.Token, price + 1));
        s.Tick(27, 2, quotes: Quote(entry.Token, price + 1));
        Assert.Single(s.Of<PartialExitFilled>());

        s.Tick(330, 1);                                                                     // 15:00: the position stays open
        Assert.Empty(s.Of<ExitRequested>());
        s.Tick(338, 0);                                                                     // 15:08, no quote
        Assert.Equal(ExitReason.Terminal, Assert.Single(s.Of<ExitRequested>()).Reason);
        Assert.Empty(s.Of<ExitFilled>());
        s.Tick(338, 5, quotes: Quote(entry.Token, 140));
        var exit = Assert.Single(s.Of<ExitFilled>());
        Assert.Equal((65, ExitReason.Terminal, 139.9m), (exit.Quantity, exit.Reason, exit.FillPrice));
        s.Tick(340, 1);
        Assert.Empty(s.Of<LiquidationFailed>());
    }

    [Theory]
    [MemberData(nameof(Enabled))]
    public void TerminalLiquidation_WithoutAFreshQuote_ReportsFailure_AndInventsNoFill(string id)
    {
        var s = new Session(id);
        var entry = s.Open();
        s.Tick(338, 0);
        s.Tick(340, 1, quotes: new ExecFixtures.Q(entry.Token, 100, 100.5, 9_000));           // 15:10, stale only
        Assert.Empty(s.Of<ExitFilled>());
        Assert.Equal(130, Assert.Single(s.Of<LiquidationFailed>()).RemainingQuantity);
        Assert.Equal(PositionState.ExitPending, s.State);
    }
}
