using System.Text.Json.Nodes;
using NiftySignal.AdaptiveObserver;
using NiftySignal.ExecutionService;
using NiftySignal.MarketSummary;
using NiftySignal.PaperEngineV2.Core.Conditions;
using NiftySignal.PaperEngineV2.Core.Config;
using NiftySignal.PaperEngineV2.Core.Evaluation;
using NiftySignal.PaperEngineV2.Core.Frames;
using NiftySignal.PaperEngineV2.Core.Metrics;
using NiftySignal.PaperEngineV2.Data;
using NiftySignal.PaperEngineV2.Execution;
using NiftySignal.PaperEngineV2.Frames;
using NiftySignal.Tests.Trading.Data;
using static NiftySignal.Tests.PaperEngineV2.FrameFixtures;
using Rig = NiftySignal.Tests.PaperEngineV2.ExecutionServicePostgresTests.Rig;
using ExitReason = NiftySignal.PaperEngineV2.Execution.ExitReason;
using QuoteSnapshot = NiftySignal.PaperEngineV2.Core.Frames.QuoteSnapshot;
using ContractAverage = NiftySignal.PaperEngineV2.Execution.ContractAverage;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>The PRICE_FLOW_DELTA pair, loaded unchanged from the shipped execution-service files. Frames and quotes are synthetic: this proves the rules, not behaviour on recorded market data.</summary>
public class PriceFlowDeltaStrategyTests
{
    internal const string Now = "PRICE_FLOW_DELTA_5_10";
    internal const string Avg = "PRICE_FLOW_DELTA_5_10_AVG5";
    static readonly string[] AllSix = [Now, Avg, "TOTAL_ACTIVITY_5_10", "TOTAL_ACTIVITY_5_10_AVG5", "TOTAL_VOTE_5_OF_6", "TOTAL_VOTE_5_OF_6_AVG5"];

    internal static readonly (string Metric, SummaryWindowId Window)[] Signals =
    [
        ("fut.price_change:raw", SummaryWindowId.W5), ("fut.enriched:raw", SummaryWindowId.W5), ("fut.enriched:raw", SummaryWindowId.W10),
        ("opt.total.delta.dir:raw", SummaryWindowId.W5), ("opt.total.delta.dir:raw", SummaryWindowId.W10),
    ];

    static readonly (string Metric, SummaryWindowId Window)[] Coverage =
    [
        ("fut.coverage_full", SummaryWindowId.W5), ("fut.coverage_full", SummaryWindowId.W10), ("opt.total.coverage_full", SummaryWindowId.W5), ("opt.total.coverage_full", SummaryWindowId.W10),
    ];

    public static TheoryData<string> Pair => new() { Now, Avg };

    static string Folder()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "NiftySignal.slnx"))) d = d.Parent;
        return Path.Combine(d!.FullName, "paper-engine-v2-strategies", "execution-service");
    }

    static string Json(string id) => File.ReadAllText(Path.Combine(Folder(), id + ".json"));

    static CompiledStrategy Shipped(string id)
    {
        var r = StrategyConfigParser.Parse(Json(id));
        Assert.True(r.IsValid, string.Join("; ", r.Errors));
        return ObserverFreshnessCoordinatorTests.Standalone(CompiledStrategy.Compile(r.Config!));
    }

    /// <summary>All nine metrics at <paramref name="direction"/> (signals) and full coverage; <paramref name="edit"/> changes one: a value, or null = absent.</summary>
    static MarketStateFrame Frame(int seq, double direction, (int Index, double? Value)? edit = null, IEnumerable<ExecFixtures.Q>? quotes = null)
    {
        var values = Signals.Select(s => (s.Metric, s.Window, Value: (double?)direction)).Concat(Coverage.Select(c => (c.Metric, c.Window, Value: (double?)1d))).ToArray();
        if (edit is { } e) values[e.Index].Value = e.Value;
        var metrics = values.Where(v => v.Value is not null).Select(v => new MetricValue(H(v.Metric), v.Window, v.Value!.Value)).Append(new MetricValue(H("vix.fresh"), SummaryWindowId.W5, 1)).ToList();
        var end = End(seq);
        var snapshots = (quotes ?? ExecFixtures.Default).Select(q => new QuoteSnapshot(q.Token, q.Bid, q.Ask, q.Qty, q.Qty, end.AddMilliseconds(-q.AgeMs), 5_000 + seq)).ToList();
        return MarketStateFrame.Create(Identity(1, seq, end), BasketId(), metrics, snapshots, [], new VixAvailability(end.AddSeconds(-2), 2, "Fresh"));
    }

    static EntrySignals Evaluate(string id, MarketStateFrame frame) => Shipped(id).EvaluateEntry(new EvaluationContext(frame, null));

    // ---- signal ----

    [Theory, MemberData(nameof(Pair))]
    public void AllFivePositive_BuysTheCall_AndAllFiveNegative_BuysThePut(string id)
    {
        Assert.Equal(new EntrySignals(Tri.True, Tri.False), Evaluate(id, Frame(26, 0.01)));
        Assert.Equal(new EntrySignals(Tri.False, Tri.True), Evaluate(id, Frame(26, -0.01)));
    }

    [Theory, MemberData(nameof(Pair))]
    public void FourOfFive_OrAZeroValue_IsNoSignal(string id)
    {
        foreach (var direction in new[] { 1d, -1d })
            for (var i = 0; i < Signals.Length; i++)
                foreach (var other in new[] { -direction, 0d })
                {
                    var s = Evaluate(id, Frame(26, direction, (i, other)));
                    Assert.True(s.BuyCall != Tri.True && s.BuyPut != Tri.True, $"{Signals[i]} = {other} against {direction}: {s}");
                }
    }

    [Theory, MemberData(nameof(Pair))]
    public void AMissingValue_OrInsufficientCoverage_IsNoSignal(string id)
    {
        foreach (var direction in new[] { 1d, -1d })
        {
            for (var i = 0; i < Signals.Length + Coverage.Length; i++)
            {
                var s = Evaluate(id, Frame(26, direction, (i, null)));
                Assert.True(s.BuyCall != Tri.True && s.BuyPut != Tri.True, $"value {i} absent: {s}");
            }

            for (var i = Signals.Length; i < Signals.Length + Coverage.Length; i++)
                Assert.Equal(new EntrySignals(Tri.False, Tri.False), Evaluate(id, Frame(26, direction, (i, 0d))));      // a partial window
        }
    }

    [Fact]
    public void TheStrategyMetrics_AreTheValuesOfTheDashboardSummaryRows()
    {
        const int bar = 120;
        var inputs = Summary(bar);
        var input = new BarInput(1, Day, MarketStateFrameBuilder.FixedClockModelVersion, "spot-atm-v1", bar, End(bar).AddSeconds(-60), End(bar), 1_000 + bar, 60, true, null);
        var frame = new MarketStateFrameBuilder().Build(input, inputs.Basket, inputs.Futures, inputs.Grids, inputs.Vix, inputs.Quotes);
        var total = inputs.Grids.Single(g => g.Kind == GridKind.Total);
        foreach (var (window, index) in new[] { (SummaryWindowId.W5, 0), (SummaryWindowId.W10, 1) })
        {
            double Read(string id) { Assert.True(frame.TryRead(H(id), window, out var v), id); return v; }
            var futures = inputs.Futures[index];
            var row = total.Rows[index];
            Assert.Equal(futures.Price.Raw!.Value, Read("fut.price_change:raw"));                       // FUTURES SUMMARY "Price Δ"
            Assert.Equal(futures.Enriched.Raw!.Value, Read("fut.enriched:raw"));                        // FUTURES SUMMARY "Enriched Δ"
            var delta = row.Greeks!.Delta;
            Assert.Equal(delta.Direction.Raw!.Value, Read("opt.total.delta.dir:raw"));                  // TOTAL SUMMARY - ATM "Delta Chg% Dir"
            Assert.Equal(delta.Ce.Change.Raw!.Value - delta.Pe.Change.Raw!.Value, Read("opt.total.delta.dir:raw"));
        }
    }

    // ---- configuration ----

    [Fact]
    public void ThePair_CarriesTheDeployedRules_AndDiffersOnlyInEntryTiming()
    {
        var now = Shipped(Now).Config;
        var avg = Shipped(Avg).Config;
        Assert.Equal((EntryTiming.Immediate, Avg5Rule.LiveMidBelowCurrentAverage), (now.Timing, now.Avg5Rule));
        Assert.Equal((EntryTiming.Avg5Pullback, Avg5Rule.LtpBelowCapturedAverage), (avg.Timing, avg.Avg5Rule));
        JsonObject Without(string id, params string[] keys) { var o = JsonNode.Parse(Json(id))!.AsObject(); foreach (var k in keys) o.Remove(k); return o; }
        Assert.Equal(Now, StrategyConfigParser.Parse(Json(Avg)).Config!.Avg5Parent);                                                           // Item 2: bound to the active trade of the original
        Assert.Equal(Without(Now, "strategyId", "version", "entryTiming").ToJsonString(), Without(Avg, "strategyId", "version", "entryTiming", "avg5Rule", "avg5Parent").ToJsonString());

        // everything but identity, entry rules and the two deployed risk limits is the contract of the strategies already running
        var mine = Without(Now, "strategyId", "version", "entry");
        var theirs = Without("TOTAL_ACTIVITY_5_10", "strategyId", "version", "entry");
        theirs["risk"]!["maxDailyLoss"] = 10000;
        theirs["risk"]!["maxDailyTrades"] = 20;
        Assert.True(JsonNode.DeepEquals(theirs, mine), mine.ToJsonString());
        foreach (var c in new[] { now, avg })
            Assert.Equal((true, 2, 50_000d, 10_000d, 20, 1, 20, 60_000), (c.Enabled, c.Lots, c.VirtualCapital, c.Risk.MaxDailyLoss, c.Risk.MaxDailyTrades, c.MaxConcurrent, c.Filters.MinCompletedBars!.Value, c.Execution.EntryOrderLifetimeMs));
    }

    [Fact]
    public void TheCapturedAverageRule_IsRefusedWhereItCannotApply_AndTheExistingStrategiesKeepTheirRule()
    {
        string With(string id, Action<JsonObject> edit) { var o = JsonNode.Parse(Json(id))!.AsObject(); edit(o); return o.ToJsonString(); }
        Assert.False(StrategyConfigParser.Parse(With(Now, o => o["avg5Rule"] = "LtpBelowCapturedAverage")).IsValid);
        Assert.False(StrategyConfigParser.Parse(With(Avg, o => o["avg5Rule"] = "LtpBelowAverage")).IsValid);
        foreach (var id in new[] { "TOTAL_ACTIVITY_5_10_AVG5", "TOTAL_VOTE_5_OF_6_AVG5" }) Assert.Equal(Avg5Rule.LiveMidBelowCurrentAverage, Shipped(id).Config.Avg5Rule);
    }

    // ---- entry ----

    sealed class Session
    {
        public PaperEngine Engine { get; }
        MarketStateFrame? _previous;
        DateTimeOffset _now;

        public Session(params string[] ids)
        {
            Engine = ExecFixtures.Engine(ids.Select(Shipped).ToList());
            for (var seq = 1; seq <= 25; seq++) Bar(seq, 0);
        }

        /// <summary>A completed bar. Every contract's captured average is 120 unless stated.</summary>
        public void Bar(int seq, double direction, double? average = 120)
        {
            var frame = Frame(seq, direction);
            ContractAverage[] averages = average is { } a ? [.. ExecFixtures.Default.Select(q => new ContractAverage(q.Token, a, seq))] : [];
            _now = End(seq);
            Engine.Step(ExecutionInput.FromFrame(frame, _previous, ExecFixtures.Allowed) with { Averages = averages });
            _previous = frame;
        }

        /// <summary>A quote update <paramref name="seconds"/> after the end of <paramref name="bar"/>.</summary>
        public void Tick(int bar, double seconds, SafetyState? safety = null, params (string Token, double Bid, double Ask, double? Ltp, int AgeMs)[] quotes)
        {
            _now = End(bar).AddSeconds(seconds);
            var snapshots = quotes.Select((q, i) => new QuoteSnapshot(q.Token, q.Bid, q.Ask, 650, 650, _now.AddMilliseconds(-q.AgeMs), 9_000 + i, q.Ltp)).ToList();
            Engine.Step(new ExecutionInput(_now, Day, 1, snapshots, new VixReading(14, _now.AddSeconds(-1)), [], safety ?? SafetyState.Healthy));
        }

        public void Ce(double seconds, double? ltp, double bid = 125, double ask = 126, int ageMs = 100, int bar = 26) => Tick(bar, seconds, null, ("CE26000", bid, ask, ltp, ageMs));

        public List<T> Of<T>(string? id = null) where T : PaperEvent => ExecFixtures.Of<T>(Engine).Where(e => id is null || e.StrategyId == id).ToList();
        public StrategyRuntime Runtime(string id) => Engine.Runtimes.Single(r => r.StrategyId == id);
    }

    [Theory]
    [InlineData(1, OptionRight.Call, "CE26000")]
    [InlineData(-1, OptionRight.Put, "PE26000")]
    public void Immediate_EntersTheRule8Contract_AtTheAsk_WithoutAnyAverage(double direction, OptionRight right, string token)
    {
        var s = new Session(Now);
        s.Bar(26, direction, average: null);
        s.Tick(26, 1, null, (token, 125, 126, null, 100));
        var fill = Assert.Single(s.Of<EntryFilled>());
        Assert.Equal((right, token, 126.10m, 130), (fill.Right, fill.Token, fill.FillPrice, fill.Quantity));
        Assert.Empty(s.Of<EntryIntentCreated>());
    }

    [Fact]
    public void Avg5_CapturesTheSelectedContractsAverage_WaitsWhileTheLtpIsNotBelowIt_ThenFillsAtTheAsk()
    {
        var s = new Session(Avg);
        s.Bar(26, 1, average: 120);
        var intent = Assert.Single(s.Of<EntryIntentCreated>());
        Assert.Equal(("CE26000", 120d, End(26).AddSeconds(60)), (intent.ReferenceToken, intent.CapturedAverage!.Value, intent.ValidUntil!.Value));

        s.Ce(1, ltp: 125);                                                       // above
        s.Ce(2, ltp: 120);                                                       // equal
        s.Ce(3, ltp: 121, bid: 110, ask: 111);                                   // the mid is below, the last traded price is not
        s.Tick(26, 4, null, ("CE25950", 110, 111, 100, 100), ("CE26000", 125, 126, 125, 100));      // another strike below proves nothing
        Assert.Empty(s.Of<EntryOrderPlaced>());

        s.Ce(5, ltp: 119.95);                                                    // below, while the mid is above
        Assert.Equal("CE26000", Assert.Single(s.Of<EntryOrderPlaced>()).Token);
        Assert.Empty(s.Of<EntryFilled>());                                       // never on the deciding quote
        s.Ce(6, ltp: 119);
        var fill = Assert.Single(s.Of<EntryFilled>());
        Assert.Equal(126.10m, fill.FillPrice);                                   // the executable ask, never the LTP
        var evidence = Assert.Single(s.Of<Avg5EntryEvidence>());
        Assert.Equal((120d, 119d, 125.5, 26), (evidence.Average, evidence.ReferenceLtp!.Value, evidence.ReferenceMid, evidence.AverageBarSeq));
    }

    [Fact]
    public void Avg5_TheCapturedPriceNeverMoves_WhenLaterBarsHaveAnotherAverage()
    {
        var s = new Session(Avg);
        s.Bar(26, 1, average: 120);
        s.Bar(27, 1, average: 140);                                              // 60 s later: still valid, a repeated signal adds nothing
        s.Tick(26, 60, null, ("CE26000", 125, 126, 130, 100));
        Assert.Empty(s.Of<EntryOrderPlaced>());
        Assert.Equal(120d, Assert.Single(s.Of<EntryIntentCreated>()).CapturedAverage);
    }

    [Fact]
    public void Avg5_AMissingStaleOrCrossedQuote_OrNoLtp_NeverTriggers()
    {
        var s = new Session(Avg);
        s.Bar(26, 1);
        s.Ce(1, ltp: null);
        s.Ce(2, ltp: 0);
        s.Ce(5, ltp: 100, ageMs: 2_001);
        s.Ce(6, ltp: 100, bid: 126, ask: 125);
        s.Tick(26, 7);
        Assert.Empty(s.Of<EntryOrderPlaced>());
        Assert.True(s.Runtime(Avg).HasPendingEntry);
        Assert.Contains("last traded price", s.Runtime(Avg).WaitReason);
    }

    [Fact]
    public void Avg5_NoAverageForTheSelectedContract_CreatesNoIntent()
    {
        var s = new Session(Avg);
        s.Bar(26, 1, average: null);
        Assert.Empty(s.Of<EntryIntentCreated>());
        Assert.Equal(RejectionReason.Avg5NotMet, Assert.Single(s.Of<EntryRejected>()).Reason);
    }

    [Theory]
    [InlineData(125, 160)]       // premium above the band
    [InlineData(115, 126)]       // spread too wide
    public void Avg5_TheExistingExecutionGatesStillApply(double bid, double ask)
    {
        var s = new Session(Avg);
        s.Bar(26, 1);
        s.Ce(1, ltp: 100, bid: bid, ask: ask);
        Assert.Empty(s.Of<EntryOrderPlaced>());
        Assert.True(s.Runtime(Avg).HasPendingEntry);
    }

    [Fact]
    public void Avg5_TheConditionIsCheckedAgainAtTheFill()
    {
        var s = new Session(Avg);
        s.Bar(26, 1);
        s.Ce(1, ltp: 119);
        s.Ce(2, ltp: 121);
        Assert.Empty(s.Of<EntryFilled>());
        Assert.Equal(RejectionReason.Avg5NotMet, Assert.Single(s.Of<EntryRejected>()).Reason);
        s.Ce(3, ltp: 119);
        s.Ce(4, ltp: 119);
        Assert.Single(s.Of<EntryFilled>());
    }

    [Fact]
    public void Avg5_TheIntentExpiresAfterSixtySeconds_AndAnOrderNeverOutlivesIt()
    {
        var s = new Session(Avg);
        s.Bar(26, 1);
        s.Ce(60.1, ltp: 100);
        Assert.Contains("validity elapsed", Assert.Single(s.Of<EntryIntentCancelled>()).Reason);
        s.Ce(61, ltp: 100);
        Assert.Empty(s.Of<EntryOrderPlaced>());
        Assert.False(s.Runtime(Avg).HasPendingEntry);

        var late = new Session(Avg);
        late.Bar(26, 1);
        late.Ce(59, ltp: 100);
        Assert.Equal(End(26).AddSeconds(60), Assert.Single(late.Of<EntryOrderPlaced>()).ExpiresAt);
        late.Ce(60.5, ltp: 100);                                                  // a quote after the validity cannot fill
        Assert.Empty(late.Of<EntryFilled>());
        Assert.Single(late.Of<EntryIntentCancelled>());
        Assert.False(late.Runtime(Avg).HasPendingEntry);
    }

    [Fact]
    public void Avg5_AFreshSignalAfterExpiry_CapturesAgain()
    {
        var s = new Session(Avg);
        s.Bar(26, 1, average: 120);
        s.Bar(28, 1, average: 131);                                               // two minutes later
        Assert.Equal([120d, 131d], s.Of<EntryIntentCreated>().Select(i => i.CapturedAverage!.Value));
        Assert.Single(s.Of<EntryIntentCancelled>());
    }

    [Fact]
    public void Avg5_IsCancelledByAnOppositeSignal_AndByAProtectiveHalt_ButNotByANeutralBar()
    {
        var s = new Session(Avg);
        s.Bar(26, 1);
        s.Tick(26, 20);
        s.Bar(27, 0);
        Assert.Empty(s.Of<EntryIntentCancelled>());
        var opposite = new Session(Avg);
        opposite.Bar(26, 1);
        opposite.Bar(27, -1);
        Assert.Equal("an opposite signal arrived", Assert.Single(opposite.Of<EntryIntentCancelled>()).Reason);
        Assert.Equal([OptionRight.Call, OptionRight.Put], opposite.Of<EntryIntentCreated>().Select(i => i.Right));

        var halted = new Session(Avg);
        halted.Bar(26, 1);
        halted.Tick(26, 1, new SafetyState(Flatten: "observer failed"), ("CE26000", 125, 126, 100, 100));
        Assert.Single(halted.Of<EntryIntentCancelled>());
        Assert.Empty(halted.Of<EntryOrderPlaced>());
    }

    // ---- exits and isolation ----

    static Session Holding(string id)
    {
        var s = new Session(id);
        s.Bar(26, 1);
        s.Ce(1, ltp: 100);
        s.Ce(2, ltp: 100);
        Assert.Single(s.Of<EntryFilled>());
        return s;
    }

    [Theory, MemberData(nameof(Pair))]
    public void ANeutralMixedOrUnavailableSignal_HoldsThePosition(string id)
    {
        var s = Holding(id);
        s.Bar(27, 0);
        s.Bar(28, 0, average: null);
        s.Tick(28, 1);
        Assert.Empty(s.Of<ExitRequested>());
        Assert.Equal(PositionState.Open, s.Runtime(id).Positions().Single().State);
    }

    [Theory, MemberData(nameof(Pair))]
    public void AllFiveOpposite_ExitsFirst_AndOpensThePutOnlyAfterTheCallIsClosed(string id)
    {
        var s = Holding(id);
        s.Bar(27, -1);
        Assert.Equal(ExitReason.OppositeSignal, Assert.Single(s.Of<ExitRequested>()).Reason);
        s.Tick(27, 0.5, null, ("PE26000", 125, 126, 100, 100));                    // no call quote: not closed, so nothing opposite
        Assert.Single(s.Of<EntryOrderPlaced>());
        s.Tick(27, 1, null, ("CE26000", 125, 126, 100, 100), ("PE26000", 125, 126, 100, 100));
        Assert.Single(s.Of<ExitFilled>());
        s.Tick(27, 2, null, ("PE26000", 125, 126, 100, 100));
        Assert.Equal(2, s.Of<EntryFilled>().Count);
        Assert.Equal(OptionRight.Put, s.Of<EntryFilled>()[1].Right);
    }

    [Fact]
    public void SixStrategies_KeepTheirOwnCapitalPositionAndTradeCount()
    {
        var s = new Session(AllSix);
        s.Bar(26, 1);                                                             // only the pair's metrics are present
        s.Ce(1, ltp: 125);
        Assert.Equal([Now], s.Of<EntryFilled>().Select(f => f.StrategyId).Concat(s.Of<EntryOrderPlaced>().Select(f => f.StrategyId)).Distinct());
        var status = s.Engine.Statuses().ToDictionary(x => x.StrategyId);
        Assert.Equal(6, status.Count);
        Assert.Equal(1, status[Now].TradesToday);
        Assert.True(status[Now].Cash < 50_000m);
        Assert.NotNull(status[Avg].Pending);
        foreach (var id in AllSix.Where(x => x != Now))
        {
            Assert.Equal((0, 50_000m), (status[id].TradesToday, status[id].Cash));
            Assert.Empty(s.Runtime(id).Positions());
        }
    }

    [Fact]
    public void JournalsAndLedgerEventsWrittenBeforeThisChangeAreUnchanged()
    {
        var quote = new QuoteSnapshot("CE26000", 125, 126, 1, 1, End(1), 7);
        var input = new ExecutionInput(End(1), Day, 1, [quote], null, [], SafetyState.Healthy);
        var json = JournaledInput.Serialize(input);
        Assert.DoesNotContain("\"Last\"", json);
        Assert.Equal(quote, JournaledInput.Deserialize(json).ToInput(null).Quotes.Single());
        var intent = new EntryIntentCreated("e", "S", "h", 1, End(1), "i", OptionRight.Call, "CE26000", false);
        Assert.DoesNotContain("CapturedAverage", EventSerializer.Serialize(intent));
        Assert.DoesNotContain("ValidUntil", EventSerializer.Serialize(intent));
    }
}

/// <summary>The captured-average entry through the real coordinator and PostgreSQL ledger, including a restart.</summary>
[Collection("PostgresTradingTests")]
public class PriceFlowDeltaCoordinatorTests
{
    [PostgresFact]
    public async Task Avg5_ASelectedContractAwayFromTheCentre_IsEnteredOnItsLtp_AndARestartReconciles()
    {
        await using var rig = await Rig.CreateAsync();
        rig.Feed.Average = _ => 118d;
        var strategy = ObserverFreshnessCoordinatorTests.Shipped(PriceFlowDeltaStrategyTests.Avg);
        var (c, _) = rig.New(strategies: [strategy]);
        async Task Cycle(ExecutionCoordinator coordinator, double ask)
        {
            rig.Feed.Observer = rig.Feed.Observer with { HeartbeatUtc = rig.Clock.Now, ProcessedThroughUtc = rig.Clock.Now.AddMilliseconds(-20), LastCompletedBarSeq = rig.Feed.Bars.Keys.Max() };
            // the strike below the centre is the Rule 8 selection (nearest to 125); the scripted tick's last traded price is its ask
            rig.Feed.Quote("CE25950", ask - 0.5, ask, rig.Clock.Now.AddMilliseconds(-50));
            rig.Feed.Quote("CE26000", 139, 140, rig.Clock.Now.AddMilliseconds(-50));
            await coordinator.RunCycleAsync(default);
        }

        for (var seq = 1; seq <= 25; seq++)
        {
            rig.Clock.Now = FrameFixtures.End(seq).AddSeconds(1);
            var metrics = new List<MetricValue>();
            foreach (var (metric, window) in PriceFlowDeltaStrategyTests.Signals) metrics.Add(new(FrameFixtures.H(metric), window, seq == 25 ? 1 : 0));
            foreach (var metric in new[] { "fut.coverage_full", "opt.total.coverage_full" })
            { metrics.Add(new(FrameFixtures.H(metric), SummaryWindowId.W5, 1)); metrics.Add(new(FrameFixtures.H(metric), SummaryWindowId.W10, 1)); }
            var end = FrameFixtures.End(seq);
            rig.Feed.Bars[seq] = MarketStateFrame.Create(FrameFixtures.Identity(1, seq, end, null, 0, true), FrameFixtures.BasketId(), metrics, [], [], new VixAvailability(end.AddSeconds(-2), 2, "Fresh"));
            await Cycle(c, 125);
        }

        var intent = Assert.Single(c.Engine!.Events.OfType<EntryIntentCreated>());
        Assert.Equal(("CE25950", 118d), (intent.ReferenceToken, intent.CapturedAverage!.Value));
        for (var i = 0; i < 3; i++) { rig.Advance(1); await Cycle(c, 125); }
        Assert.Empty(c.Engine.Events.OfType<EntryOrderPlaced>());
        for (var i = 0; i < 3; i++) { rig.Advance(1); await Cycle(c, 111); }
        Assert.Equal(("CE25950", 111.10m), c.Engine.Events.OfType<EntryFilled>().Select(f => (f.Token, f.FillPrice)).Single());

        var events = await rig.CountAsync("pev2_events");
        var (restarted, _) = rig.New(strategies: [strategy]);
        await c.DisposeAsync();
        rig.Advance(1);
        await Cycle(restarted, 111);
        Assert.True(restarted.Snapshot!.Reconciled, string.Join("; ", restarted.Snapshot.Conditions));
        Assert.Equal(PositionState.Open, restarted.Engine!.Runtimes.Single().Positions().Single().State);
        Assert.Equal(events, await rig.CountAsync("pev2_events"));
    }
}
