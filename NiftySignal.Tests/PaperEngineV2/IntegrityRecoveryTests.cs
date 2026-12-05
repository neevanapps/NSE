using NiftySignal.ExecutionService;
using NiftySignal.PaperEngineV2.Core.Frames;
using NiftySignal.PaperEngineV2.Core.Metrics;
using NiftySignal.PaperEngineV2.Data;
using NiftySignal.PaperEngineV2.Execution;
using static NiftySignal.Tests.PaperEngineV2.FrameFixtures;
using ExitReason = NiftySignal.PaperEngineV2.Execution.ExitReason;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>Contaminated bars in the strategy runtime, on the six shipped configurations with synthetic frames and quotes: the recovery window, intents, exits and replay.</summary>
public class IntegrityRecoveryTests
{
    const string Now = PriceFlowDeltaStrategyTests.Now, Avg = PriceFlowDeltaStrategyTests.Avg;
    static readonly string[] AllSix = [Now, Avg, "TOTAL_ACTIVITY_5_10", "TOTAL_ACTIVITY_5_10_AVG5", "TOTAL_VOTE_5_OF_6", "TOTAL_VOTE_5_OF_6_AVG5"];
    static readonly IntegrityState Gap = new("futures data gap");

    public static TheoryData<string, int> Lookbacks => new()
    {
        { "TOTAL_VOTE_5_OF_6", 10 }, { "TOTAL_VOTE_5_OF_6_AVG5", 10 }, { "TOTAL_ACTIVITY_5_10", 10 }, { "TOTAL_ACTIVITY_5_10_AVG5", 10 }, { Now, 10 }, { Avg, 10 },
    };

    static MarketStateFrame Frame(int seq, double direction)
    {
        var metrics = PriceFlowDeltaStrategyTests.Signals.Select(s => new MetricValue(H(s.Metric), s.Window, direction)).ToList();
        foreach (var metric in new[] { "fut.coverage_full", "opt.total.coverage_full" })
        { metrics.Add(new(H(metric), SummaryWindowId.W5, 1)); metrics.Add(new(H(metric), SummaryWindowId.W10, 1)); }
        metrics.Add(new(H("vix.fresh"), SummaryWindowId.W5, 1));
        var end = End(seq);
        var quotes = ExecFixtures.Default.Select(q => new QuoteSnapshot(q.Token, q.Bid, q.Ask, q.Qty, q.Qty, end.AddMilliseconds(-q.AgeMs), 5_000 + seq)).ToList();
        return MarketStateFrame.Create(Identity(1, seq, end), BasketId(), metrics, quotes, [], new VixAvailability(end.AddSeconds(-2), 2, "Fresh"));
    }

    sealed class Session
    {
        public PaperEngine Engine { get; }
        public ListOpportunitySink Opportunities { get; } = new();
        public List<ExecutionInput> Inputs { get; } = [];
        MarketStateFrame? _previous;

        public Session(IntegrityState? integrity, params string[] ids)
        {
            Engine = new PaperEngine(ids.Select(ObserverFreshnessCoordinatorTests.Shipped).ToList(), ExecFixtures.Options(), null, Opportunities);
            for (var seq = 1; seq <= 25; seq++) Bar(seq, 0, integrity);
        }

        void Step(ExecutionInput input) { Inputs.Add(input); Engine.Step(input); }

        public void Bar(int seq, double direction, IntegrityState? integrity)
        {
            var frame = Frame(seq, direction);
            ContractAverage[] averages = [.. ExecFixtures.Default.Select(q => new ContractAverage(q.Token, 120, seq))];
            Step(ExecutionInput.FromFrame(frame, _previous, ExecFixtures.Allowed) with { Averages = averages, Integrity = integrity });
            _previous = frame;
        }

        /// <summary>A quote of the ATM call (or of <paramref name="token"/>) <paramref name="seconds"/> after the end of <paramref name="bar"/>.</summary>
        public void Tick(int bar, double seconds, double ltp = 125, int ageMs = 100, SafetyState? safety = null, IntegrityState? integrity = null, string token = "CE26000", DateTimeOffset? at = null)
        {
            var now = at ?? End(bar).AddSeconds(seconds);
            Step(new ExecutionInput(now, Day, 1, [new QuoteSnapshot(token, 125, 126, 650, 650, now.AddMilliseconds(-ageMs), 9_000 + Inputs.Count, ltp)], new VixReading(14, now.AddSeconds(-1)), [],
                safety ?? SafetyState.Healthy, Integrity: integrity ?? IntegrityState.Clean));
        }

        public void Quote(DateTimeOffset now, double bid, double ask) =>
            Step(new ExecutionInput(now, Day, 1, [new QuoteSnapshot("CE26000", bid, ask, 650, 650, now.AddMilliseconds(-100), 9_000 + Inputs.Count, bid)], new VixReading(14, now.AddSeconds(-1)), [], SafetyState.Healthy, Integrity: IntegrityState.Clean));

        public List<T> Of<T>() where T : PaperEvent => ExecFixtures.Of<T>(Engine);
        public StrategyRuntime Runtime(string id) => Engine.Runtimes.Single(r => r.StrategyId == id);
        public string[] Ledger() => Engine.Events.Select(e => $"{e.Kind} {EventSerializer.Serialize(e)}").ToArray();
    }

    [Theory, MemberData(nameof(Lookbacks))]
    public void TheLookback_ComesFromTheShippedConfiguration(string id, int bars) =>
        Assert.Equal(bars, StrategyRuntime.LookbackBars(ObserverFreshnessCoordinatorTests.Shipped(id).Config));

    [Theory, MemberData(nameof(Lookbacks))]
    public void AContaminatedBar_BlocksUntilTheLookbackIsCleanAgain_AndARepeatStartsOver(string id, int bars)
    {
        var s = new Session(IntegrityState.Clean, id);
        var runtime = s.Runtime(id);
        s.Bar(26, 0, Gap);
        Assert.Equal((26, bars), runtime.Recovery);
        s.Bar(27, 0, IntegrityState.Clean);
        s.Bar(28, 0, new IntegrityState("option data gap"));           // again, before recovery finished
        for (var seq = 29; seq < 28 + bars; seq++)
        {
            s.Bar(seq, 0, IntegrityState.Clean);
            Assert.Equal((28, 28 + bars - seq), runtime.Recovery);
        }

        s.Bar(28 + bars, 0, IntegrityState.Clean);
        Assert.Equal((0, 0), runtime.Recovery);
    }

    [Theory, InlineData(Now), InlineData(Avg)]
    public void ASignalInAContaminatedWindow_CreatesNothing_AndIsRecordedAsSuch_ThenWorksAfterTenCleanBars(string id)
    {
        var s = new Session(IntegrityState.Clean, id);
        s.Bar(26, 0, Gap);
        for (var seq = 27; seq <= 35; seq++) { s.Bar(seq, 1, IntegrityState.Clean); s.Tick(seq, 1, ltp: 100); }
        Assert.Empty(s.Of<EntryIntentCreated>());
        Assert.Empty(s.Of<EntryOrderPlaced>());
        Assert.Empty(s.Of<EntryFilled>());
        Assert.Equal(10, s.Opportunities.Rows.Count(r => r.Reason == "ContaminatedWindow"));
        s.Bar(36, 1, IntegrityState.Clean);                             // the tenth clean bar: 27..36
        s.Tick(36, 1, ltp: 100);
        s.Tick(36, 2, ltp: 100);
        Assert.Single(s.Of<EntryFilled>());
    }

    [Fact]
    public void AVoteStrategy_ReadsTenBarWindowsSinceTheRedesign_SoItWaitsTheSameTenCleanBars()
    {
        // before the Item 3 redesign the vote read only 5-bar windows and was free after five clean bars; it now reads 5- and 10-bar windows, so its lookback is ten
        var s = new Session(IntegrityState.Clean, "TOTAL_VOTE_5_OF_6", Now);
        s.Bar(26, 0, Gap);
        for (var seq = 27; seq <= 31; seq++) s.Bar(seq, 0, IntegrityState.Clean);
        Assert.Equal((26, 5), s.Runtime("TOTAL_VOTE_5_OF_6").Recovery);
        Assert.Equal((26, 5), s.Runtime(Now).Recovery);
        for (var seq = 32; seq <= 36; seq++) s.Bar(seq, 0, IntegrityState.Clean);
        Assert.Equal((0, 0), s.Runtime("TOTAL_VOTE_5_OF_6").Recovery);
    }

    [Theory, InlineData("bar"), InlineData("timer"), InlineData("earlier")]
    public void APendingAvg5Entry_IsCancelled_AndNeverOrderedAfterwards(string how)
    {
        var s = new Session(IntegrityState.Clean, Avg);
        s.Bar(26, 1, IntegrityState.Clean);
        Assert.True(s.Runtime(Avg).HasPendingEntry);
        if (how == "bar") s.Bar(27, 1, Gap);
        else if (how == "timer") s.Tick(26, 1, safety: new SafetyState(EntryBlock: "feed interrupted: no futures data", Invalidate: "feed interrupted: no futures data"));
        else s.Tick(26, 1, integrity: new IntegrityState(null, 26, "broker disconnection"));

        Assert.Single(s.Of<EntryIntentCancelled>());
        Assert.False(s.Runtime(Avg).HasPendingEntry);
        s.Tick(27, 2, ltp: 100);
        s.Tick(27, 3, ltp: 100);
        Assert.Empty(s.Of<EntryOrderPlaced>());
    }

    [Fact]
    public void AnOrderNotYetFilled_IsNeverFilledOnceTheWindowIsContaminated()
    {
        var s = new Session(IntegrityState.Clean, Now);
        s.Bar(26, 1, IntegrityState.Clean);
        Assert.Single(s.Of<EntryOrderPlaced>());
        s.Tick(26, 1, integrity: new IntegrityState(null, 26, "broker disconnection"));          // a perfectly fresh quote arrives with the finding
        s.Tick(26, 2);
        Assert.Empty(s.Of<EntryFilled>());
    }

    static Session HoldingCall()
    {
        var s = new Session(IntegrityState.Clean, Now);
        s.Bar(26, 1, IntegrityState.Clean);
        s.Tick(26, 1);
        Assert.Single(s.Of<EntryFilled>());
        return s;
    }

    [Fact]
    public void AnOppositeSignalOnAContaminatedWindow_NeitherExitsNorReverses()
    {
        var s = HoldingCall();
        s.Bar(27, -1, Gap);
        s.Tick(27, 1);
        s.Tick(27, 2, token: "PE26000");
        Assert.Empty(s.Of<ExitRequested>());
        Assert.Single(s.Of<EntryFilled>());
        Assert.Equal(PositionState.Open, s.Runtime(Now).Positions().Single().State);
    }

    [Fact]
    public void AProtectiveExit_WorksInAContaminatedWindow_ButOnlyOnAFreshLaterQuote()
    {
        var s = HoldingCall();
        s.Bar(27, 0, Gap);
        var why = SafetyState.InterruptionPrefix + " the protective limit of 30 s";
        var flatten = new SafetyState(why, why, why);
        s.Tick(27, 40, ageMs: 40_000, safety: flatten);                // only the quote from before the interruption exists
        Assert.Equal(why, Assert.Single(s.Of<ExitRequested>()).Detail);
        s.Tick(27, 50, ageMs: 50_000, safety: flatten);
        Assert.Empty(s.Of<ExitFilled>());                              // never filled from a stale quote
        Assert.Equal(PositionState.ExitPending, s.Runtime(Now).Positions().Single().State);
        s.Tick(27, 60);                                                // the feed is back
        var filled = Assert.Single(s.Of<ExitFilled>());
        Assert.Equal((ExitReason.Protective, why), (filled.Reason, filled.Detail));
    }

    [Fact]
    public void EndOfDayLiquidation_IsNotBlockedByAContaminatedWindow()
    {
        var s = HoldingCall();
        s.Bar(27, 0, Gap);
        var close = new DateTimeOffset(Day.ToDateTime(new TimeOnly(15, 20)), TimeSpan.FromHours(5.5)).ToUniversalTime();
        s.Tick(27, 0, at: close.AddMinutes(0));
        for (var i = 1; i <= 400 && s.Of<ExitFilled>().Count == 0; i++) s.Tick(27, 0, at: close.AddSeconds(i));
        Assert.Single(s.Of<ExitFilled>());
        Assert.Equal(PositionState.Closed, s.Runtime(Now).Positions().Single().State);
    }

    [Fact]
    public void APartialProfitExit_StillWorks_InAContaminatedWindow()
    {
        var s = HoldingCall();
        s.Bar(27, 0, Gap);
        var now = End(27).AddSeconds(1);
        s.Quote(now, 250, 251);                                         // far above every configured partial target
        s.Quote(now.AddSeconds(1), 250, 251);
        Assert.Single(s.Of<PartialExitRequested>());
        Assert.Single(s.Of<PartialExitFilled>());
        Assert.Equal(PositionState.Open, s.Runtime(Now).Positions().Single().State);
    }

    [Fact]
    public void ASafetyFlatten_StillExits_InAContaminatedWindow_AndTheDailyLossLimitStillRecordsABreach()
    {
        var strategy = ExecFixtures.Strat(edit: o => o["risk"] = System.Text.Json.Nodes.JsonNode.Parse("""{ "maxDailyLoss": 100, "maxDailyTrades": 5, "onBreach": { "blockEntries": true, "liquidation": "ExitOpenPositions" } }"""));
        var engine = ExecFixtures.Engine([strategy]);
        MarketStateFrame? previous = null;
        void Bar(int seq, double dir, double fut, IntegrityState mark)
        {
            var frame = ExecFixtures.Fr(seq, dir, fut);
            engine.Step(ExecutionInput.FromFrame(frame, previous, ExecFixtures.Allowed) with { Integrity = mark });
            previous = frame;
        }

        void Tick(int bar, double seconds, double bid)
        {
            var now = End(bar).AddSeconds(seconds);
            engine.Step(new ExecutionInput(now, Day, 1, [new QuoteSnapshot("CE26000", bid, bid + 1, 650, 650, now.AddMilliseconds(-100), (long)(bar * 100 + seconds), bid)], null, [], SafetyState.Healthy, Integrity: IntegrityState.Clean));
        }

        for (var seq = 1; seq <= 4; seq++) Bar(seq, 0, 1, IntegrityState.Clean);
        Bar(5, 10, 1, IntegrityState.Clean);
        Tick(5, 1, 125);
        Tick(5, 2, 125);
        Assert.Single(ExecFixtures.Of<EntryFilled>(engine));
        Bar(6, 0, -60, Gap);                                            // the discretionary exit condition holds, but the window is contaminated
        Assert.Empty(ExecFixtures.Of<ExitRequested>(engine));
        Tick(6, 1, 60);                                                  // the loss is only unrealized: the daily limit counts realized loss
        var flatten = new SafetyState("x", "x", "x");
        engine.Step(new ExecutionInput(End(6).AddSeconds(2), Day, 1, [new QuoteSnapshot("CE26000", 60, 61, 650, 650, End(6).AddSeconds(1.9), 700, 60)], null, [], flatten, Integrity: IntegrityState.Clean));
        Tick(6, 3, 60);
        Assert.Single(ExecFixtures.Of<ExitFilled>(engine));
        Assert.Single(ExecFixtures.Of<RiskBreached>(engine));
    }

    [Fact]
    public void APendingProtectiveExit_SurvivesAJournalReplay_AndFillsAfterwards()
    {
        var s = HoldingCall();
        s.Bar(27, 0, Gap);
        var why = SafetyState.InterruptionPrefix + " the protective limit of 30 s";
        s.Tick(27, 40, ageMs: 40_000, safety: new SafetyState(why, why, why));
        Assert.Equal(PositionState.ExitPending, s.Runtime(Now).Positions().Single().State);

        var replay = new PaperEngine([ObserverFreshnessCoordinatorTests.Shipped(Now)], ExecFixtures.Options());
        MarketStateFrame? previous = null;
        foreach (var input in s.Inputs)
        {
            var back = JournaledInput.Deserialize(JournaledInput.Serialize(input)).ToInput(previous);
            replay.Step(back);
            previous = back.Frame ?? previous;
        }

        var runtime = replay.Runtimes.Single();
        Assert.Equal(PositionState.ExitPending, runtime.Positions().Single().State);
        Assert.Equal(s.Runtime(Now).Recovery, runtime.Recovery);
        var now = End(27).AddSeconds(60);
        replay.Step(new ExecutionInput(now, Day, 1, [new QuoteSnapshot("CE26000", 125, 126, 650, 650, now.AddMilliseconds(-100), 99_999, 125)], null, [], SafetyState.Healthy, Integrity: IntegrityState.Clean));
        Assert.Equal(why, Assert.Single(ExecFixtures.Of<ExitFilled>(replay)).Detail);
    }

    [Fact]
    public void ACleanSession_ProducesTheSameLedger_WithAndWithoutTheMark()
    {
        string[] Run(IntegrityState? mark)
        {
            var s = new Session(mark, AllSix);
            for (var seq = 26; seq <= 60; seq++)
            {
                s.Bar(seq, (seq / 7 % 3) - 1, mark);
                s.Tick(seq, 1, ltp: 100);
                s.Tick(seq, 2, ltp: 100, token: "PE26000");
                s.Tick(seq, 3, ltp: 100);
            }

            Assert.NotEmpty(s.Of<EntryFilled>());
            Assert.NotEmpty(s.Of<ExitFilled>());
            return s.Ledger();
        }

        Assert.Equal(Run(null), Run(IntegrityState.Clean));
    }

    [Fact]
    public void TheJournal_KeepsTheMark_AReplayReproducesTheLedger_AndAnUnmarkedRowIsUnchanged()
    {
        var s = new Session(IntegrityState.Clean, AllSix);
        s.Bar(26, 1, IntegrityState.Clean);
        s.Bar(27, 1, Gap);
        for (var seq = 28; seq <= 45; seq++) { s.Bar(seq, 1, IntegrityState.Clean); s.Tick(seq, 1, ltp: 100); s.Tick(seq, 2, ltp: 100); }

        var replay = new PaperEngine(AllSix.Select(ObserverFreshnessCoordinatorTests.Shipped).ToList(), ExecFixtures.Options());
        MarketStateFrame? previous = null;
        foreach (var input in s.Inputs)
        {
            var back = JournaledInput.Deserialize(JournaledInput.Serialize(input)).ToInput(previous);
            Assert.Equal(input.Integrity, back.Integrity);
            replay.Step(back);
            previous = back.Frame ?? previous;
        }

        Assert.Equal(s.Ledger(), replay.Events.Select(e => $"{e.Kind} {EventSerializer.Serialize(e)}").ToArray());

        var unmarked = JournaledInput.Serialize(s.Inputs[0] with { Integrity = null });
        Assert.DoesNotContain("Integrity", unmarked);
        Assert.Null(JournaledInput.Deserialize(unmarked).Integrity);
    }
}
