using System.Text.Json.Nodes;
using NiftySignal.PaperEngineV2.Core.Conditions;
using NiftySignal.PaperEngineV2.Core.Config;
using NiftySignal.PaperEngineV2.Core.Evaluation;
using NiftySignal.PaperEngineV2.Core.Frames;
using NiftySignal.PaperEngineV2.Core.Metrics;
using NiftySignal.PaperEngineV2.Execution;
using Xunit;
using static NiftySignal.Tests.PaperEngineV2.FrameFixtures;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>
/// NSE Improvement Plan 2026-12-05, Items 2, 3, 5 and 6, against the SHIPPED strategy files and the real runtime. Frames and quotes are synthetic (this proves the rules, not behaviour on recorded sessions).
/// </summary>
public sealed class ImprovementPlanTests
{
    static string Folder()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "NiftySignal.slnx"))) d = d.Parent;
        return Path.Combine(d!.FullName, "paper-engine-v2-strategies", "execution-service");
    }

    static string Json(string id) => File.ReadAllText(Path.Combine(Folder(), id + ".json"));

    static CompiledStrategy Load(string id, Action<JsonObject>? edit = null)
    {
        var text = Json(id);
        if (edit is not null) { var o = JsonNode.Parse(text)!.AsObject(); edit(o); text = o.ToJsonString(); }
        var r = StrategyConfigParser.Parse(text);
        Assert.True(r.IsValid, id + ": " + string.Join("; ", r.Errors));
        return CompiledStrategy.Compile(r.Config!);
    }

    static MarketStateFrame Frame(int seq, IReadOnlyDictionary<(string Id, SummaryWindowId W), double> values, bool coverage = true)
    {
        var end = End(seq);
        var metrics = values.Select(v => new MetricValue(H(v.Key.Id), v.Key.W, v.Value)).ToList();
        if (coverage)
            foreach (var id in new[] { "opt.total.coverage_full", "fut.coverage_full" })
                foreach (var w in new[] { SummaryWindowId.W5, SummaryWindowId.W10 }) metrics.Add(new MetricValue(H(id), w, 1));
        var quotes = ExecFixtures.Default.Select(q => new QuoteSnapshot(q.Token, q.Bid, q.Ask, q.Qty, q.Qty, end.AddMilliseconds(-q.AgeMs), 5_000 + seq)).ToList();
        return MarketStateFrame.Create(Identity(1, seq, end), BasketId(), metrics, quotes, [], new VixAvailability(end.AddSeconds(-2), 2, "Fresh"));
    }

    static EntrySignals Evaluate(string id, IReadOnlyDictionary<(string, SummaryWindowId), double> values) =>
        Load(id).EvaluateEntry(new EvaluationContext(Frame(30, values), null));

    static Dictionary<(string, SummaryWindowId), double> Values(params (string Id, double? W5, double? W10)[] rows)
    {
        var d = new Dictionary<(string, SummaryWindowId), double>();
        foreach (var (id, w5, w10) in rows)
        {
            if (w5 is { } a) d[(id, SummaryWindowId.W5)] = a;
            if (w10 is { } b) d[(id, SummaryWindowId.W10)] = b;
        }

        return d;
    }

    // ================= Item 3: TOTAL_VOTE_5_OF_6 =================

    const string Price = "opt.total.price.dir:raw", Enriched = "opt.total.enriched.dir:raw", Oi = "opt.total.oi.dir:raw", Delta = "opt.total.delta.dir:raw", Activity = "opt.total.activity.dir:raw", Ofi5 = "opt.total.ofi5.dir:raw";

    static Dictionary<(string, SummaryWindowId), double> SixFamilies(double price5 = 1, double price10 = 1, double enriched5 = 1, double enriched10 = 1, double oi = 1, double delta5 = 1, double delta10 = 1, double activity = 1, double ofi5W5 = 1, double ofi5W10 = 1)
    {
        var v = Values((Price, price5, price10), (Enriched, enriched5, enriched10), (Oi, oi, null), (Delta, delta5, delta10), (Activity, activity, null), (Ofi5, ofi5W5, ofi5W10));
        v[("opt.total.microdev_inv.dir:raw", SummaryWindowId.W5)] = 99;           // the removed family: whatever it says, it never votes
        return v;
    }

    [Fact]
    public void TotalVote_SixOfSix_AndFiveOfSix_Enter_FourOfSix_DoesNot_InBothDirections()
    {
        var call = Evaluate("TOTAL_VOTE_5_OF_6", SixFamilies());
        Assert.Equal((Tri.True, Tri.False), (call.BuyCall, call.BuyPut));
        var five = Evaluate("TOTAL_VOTE_5_OF_6", SixFamilies(activity: -1));
        Assert.Equal((Tri.True, Tri.False), (five.BuyCall, five.BuyPut));
        var four = Evaluate("TOTAL_VOTE_5_OF_6", SixFamilies(activity: -1, oi: -1));
        Assert.Equal((Tri.False, Tri.False), (four.BuyCall, four.BuyPut));
        var put = Evaluate("TOTAL_VOTE_5_OF_6", SixFamilies(-1, -1, -1, -1, -1, -1, -1, -1, -1, -1));
        Assert.Equal((Tri.False, Tri.True), (put.BuyCall, put.BuyPut));
        var fivePut = Evaluate("TOTAL_VOTE_5_OF_6", SixFamilies(-1, -1, -1, -1, -1, -1, -1, 1, -1, -1));
        Assert.Equal((Tri.False, Tri.True), (fivePut.BuyCall, fivePut.BuyPut));
    }

    [Fact]
    public void TotalVote_ADualWindowFamilyVotesOnlyWhenBothWindowsAgree_ConflictAndNeutralAbstain_TheDenominatorStaysSix()
    {
        // price: 5-bar up, 10-bar down => abstains; the other five still vote => 5 of 6
        var conflictOnly = Evaluate("TOTAL_VOTE_5_OF_6", SixFamilies(price10: -1));
        Assert.Equal(Tri.True, conflictOnly.BuyCall);
        // a second abstention (neutral 5-bar delta) leaves four votes: no entry, and the abstentions did NOT shrink the denominator to make it five of five
        var twoAbstentions = Evaluate("TOTAL_VOTE_5_OF_6", SixFamilies(price10: -1, delta5: 0));
        Assert.Equal((Tri.False, Tri.False), (twoAbstentions.BuyCall, twoAbstentions.BuyPut));
        // the single-window families use their 5-bar direction only
        Assert.Equal(Tri.True, Evaluate("TOTAL_VOTE_5_OF_6", SixFamilies(oi: 1, activity: 1, price10: -1)).BuyCall);
    }

    [Fact]
    public void TotalVote_AMissingInputIsUnknown_NeverAFabricatedVote_AndMicroDevNeverVotes()
    {
        var missing = SixFamilies();
        missing.Remove((Ofi5, SummaryWindowId.W10));
        var r = Evaluate("TOTAL_VOTE_5_OF_6", missing);
        Assert.Equal(Tri.Unknown, r.BuyCall);                                  // one window of a bullish family is missing: the bullish count is undecidable, never a partial count
        Assert.Equal(Tri.False, r.BuyPut);                                     // while the bearish side is decided: that family's other window already disagrees, so it cannot vote bearish
        // only four real families agree: a strongly positive MicroDev does not make a fifth
        var micro = SixFamilies(activity: -1, oi: -1);
        micro[("opt.total.microdev_inv.dir:raw", SummaryWindowId.W5)] = 1_000;
        Assert.Equal(Tri.False, Evaluate("TOTAL_VOTE_5_OF_6", micro).BuyCall);
        // incomplete coverage of the window blocks the vote
        var noCoverage = Load("TOTAL_VOTE_5_OF_6").EvaluateEntry(new EvaluationContext(Frame(30, SixFamilies(), coverage: false), null));
        Assert.NotEqual(Tri.True, noCoverage.BuyCall);
    }

    [Fact]
    public void TotalVote_TheRevisionBoundaryIsAVersionBump_ButTheIdentityIsUnchanged()
    {
        var vote = Load("TOTAL_VOTE_5_OF_6").Config;
        var avg = Load("TOTAL_VOTE_5_OF_6_AVG5").Config;
        Assert.True(vote.Identity.Version >= 4, "the redesigned entry is version 4 or later; versions 1-3 are the earlier MicroDev vote");
        Assert.Equal("TOTAL_VOTE_5_OF_6", avg.Avg5Parent);
        Assert.False(System.IO.File.Exists(Path.Combine(Folder(), "OPTIONS_VOTE_5_OF_6.json")));
    }

    // ================= Item 5: FUT_OPT_VOTE_7_OF_9 and FUT_DEPTH_L5_5_10 =================

    const string FutEnriched = "fut.enriched:raw", DepthInv = "fut.depth_imb_l5_inv:raw", DepthRaw = "fut.depth_imb_l5:raw", FutOfi5 = "fut.ofi5:raw";

    static Dictionary<(string, SummaryWindowId), double> NineFamilies(int bullish)
    {
        // order of the nine families; the first <bullish> are +1, the rest -1
        (string Id, bool Dual)[] families = [(FutEnriched, true), (DepthInv, true), (FutOfi5, true), (Price, true), (Delta, true), (Enriched, true), (Ofi5, true), (Oi, false), (Activity, false)];
        var v = new Dictionary<(string, SummaryWindowId), double>();
        for (var i = 0; i < families.Length; i++)
        {
            var s = i < bullish ? 1d : -1d;
            v[(families[i].Id, SummaryWindowId.W5)] = s;
            if (families[i].Dual) v[(families[i].Id, SummaryWindowId.W10)] = s;
        }

        return v;
    }

    [Theory]
    [InlineData(9, Tri.True, Tri.False), InlineData(8, Tri.True, Tri.False), InlineData(7, Tri.True, Tri.False), InlineData(6, Tri.False, Tri.False), InlineData(5, Tri.False, Tri.False),
     InlineData(4, Tri.False, Tri.False), InlineData(3, Tri.False, Tri.False), InlineData(2, Tri.False, Tri.True), InlineData(0, Tri.False, Tri.True)]
    public void FutOptVote_NeedsSevenOfNineFamiliesInTheSameDirection(int bullish, Tri call, Tri put)
    {
        var r = Evaluate("FUT_OPT_VOTE_7_OF_9", NineFamilies(bullish));
        Assert.Equal((call, put), (r.BuyCall, r.BuyPut));
    }

    [Fact]
    public void FutOptVote_UsesTheOnceInvertedDepth_NeverTheRawMetric_AbstainsOnConflictAndNeutral_AndNeverFabricatesAVote()
    {
        // seven bullish families where the DEPTH family is bullish only through its inverted metric; the raw metric (opposite sign, as stored) must be ignored
        var v = NineFamilies(9);
        v[(DepthRaw, SummaryWindowId.W5)] = -1; v[(DepthRaw, SummaryWindowId.W10)] = -1;
        v[(Activity, SummaryWindowId.W5)] = -1; v[(Oi, SummaryWindowId.W5)] = -1;               // two bearish => 7 bullish
        Assert.Equal(Tri.True, Evaluate("FUT_OPT_VOTE_7_OF_9", v).BuyCall);
        // a dual-window conflict makes the family abstain: 7 -> 6, and the denominator stays nine
        var conflict = NineFamilies(7);
        conflict[(FutEnriched, SummaryWindowId.W10)] = -1;
        Assert.Equal((Tri.False, Tri.False), (Evaluate("FUT_OPT_VOTE_7_OF_9", conflict).BuyCall, Evaluate("FUT_OPT_VOTE_7_OF_9", conflict).BuyPut));
        // a neutral window abstains
        var neutral = NineFamilies(7);
        neutral[(Price, SummaryWindowId.W5)] = 0;
        Assert.Equal(Tri.False, Evaluate("FUT_OPT_VOTE_7_OF_9", neutral).BuyCall);
        // a missing input is Unknown (no entry), never a vote
        var missing = NineFamilies(9);
        missing.Remove((DepthInv, SummaryWindowId.W10));
        var r = Evaluate("FUT_OPT_VOTE_7_OF_9", missing);
        Assert.Equal(Tri.Unknown, r.BuyCall);
        Assert.Equal(Tri.False, r.BuyPut);
    }

    [Theory]
    [InlineData(1, 1, Tri.True, Tri.False), InlineData(-1, -1, Tri.False, Tri.True), InlineData(1, -1, Tri.False, Tri.False), InlineData(-1, 1, Tri.False, Tri.False),
     InlineData(0, 1, Tri.False, Tri.False), InlineData(1, 0, Tri.False, Tri.False), InlineData(0, 0, Tri.False, Tri.False), InlineData(0, -1, Tri.False, Tri.False)]
    public void DepthStrategy_BothInvertedWindowsMustAgreeStrictly(double w5, double w10, Tri call, Tri put)
    {
        var r = Evaluate("FUT_DEPTH_L5_5_10", Values((DepthInv, w5, w10)));
        Assert.Equal((call, put), (r.BuyCall, r.BuyPut));
    }

    [Fact]
    public void DepthStrategy_AnUnavailableWindowIsUnknown_AndTheRawMetricIsNotRead()
    {
        var r = Evaluate("FUT_DEPTH_L5_5_10", Values((DepthInv, 1, null)));
        Assert.Equal((Tri.Unknown, Tri.False), (r.BuyCall, r.BuyPut));          // the 5-bar window already rules the bearish side out; the bullish side cannot be decided without the 10-bar window
        var rawOnly = Evaluate("FUT_DEPTH_L5_5_10", Values((DepthRaw, -1, -1)));
        Assert.Equal((Tri.Unknown, Tri.Unknown), (rawOnly.BuyCall, rawOnly.BuyPut));            // raw -1/-1 would be CE after one inversion; the strategy reads only the inverted metric
    }

    [Fact]
    public void TheFourNewStrategiesAreIndependentPaperStrategies_WithTheSharedRiskAndPremiumRules()
    {
        foreach (var id in new[] { "FUT_OPT_VOTE_7_OF_9", "FUT_OPT_VOTE_7_OF_9_AVG5", "FUT_DEPTH_L5_5_10", "FUT_DEPTH_L5_5_10_AVG5" })
        {
            var c = Load(id).Config;
            Assert.True(c.Enabled);
            Assert.Equal((100d, 150d), (c.Premium.Min, c.Premium.Max));
            Assert.Equal((2, 1, 20), (c.Lots, c.MaxConcurrent, c.Risk.MaxDailyTrades));
            Assert.Equal(OnOppositeEntrySignal.ExitThenEnterOpposite, c.OnOppositeEntrySignal);       // close first, then open the opposite side
            Assert.Equal(id.EndsWith("_AVG5", StringComparison.Ordinal) ? id[..^5] : null, c.Avg5Parent);
        }
    }

    // ================= engine rig =================

    sealed class Rig
    {
        public PaperEngine Engine { get; }
        MarketStateFrame? _previous;
        int _tick;
        DateTimeOffset _now;
        public int Seq { get; private set; }

        public Rig(IEnumerable<CompiledStrategy> strategies, ActivityEntryFilter? activity = null, TimeOnly? entryNotBefore = null)
        {
            var options = entryNotBefore is null ? ExecFixtures.Options() : WithGate(ExecFixtures.Options(), entryNotBefore);
            Engine = new PaperEngine(strategies, options with { Activity = activity ?? ActivityEntryFilter.Off });
            Assert.Empty(Engine.ActivationFailures);
        }

        static ExecutionOptions WithGate(ExecutionOptions o, TimeOnly? gate) =>
            new(o.TerminalRetryUntil, o.CostSchedules, o.LotSizes, o.Times with { EntryNotBefore = gate }) { Activity = o.Activity };

        /// <summary>Puts the morning gate in force on the live runtimes (their state is kept): the situation of a pending order or Avg5 intent restored from a journal written under another setting.</summary>
        public void SetGate(TimeOnly gate)
        {
            var field = typeof(StrategyRuntime).GetField("_options", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            foreach (var runtime in Engine.Runtimes) field.SetValue(runtime, WithGate((ExecutionOptions)field.GetValue(runtime)!, gate));
        }

        public List<T> Of<T>() where T : PaperEvent => Engine.Events.OfType<T>().ToList();

        public List<T> Of<T>(string strategy) where T : PaperEvent => Engine.Events.OfType<T>().Where(e => e.StrategyId == strategy).ToList();

        public void Bar(int seq, IReadOnlyDictionary<(string, SummaryWindowId), double> values, ContractAverage[]? averages = null)
        {
            var frame = Frame(seq, values);
            Seq = seq; _now = frame.Identity.BarEndAvailableAt;
            Engine.Step(ExecutionInput.FromFrame(frame, _previous, ExecFixtures.Allowed) with { Safety = SafetyState.Healthy, Averages = averages ?? [] });
            _previous = frame;
        }

        public void Flat(int through, IReadOnlyDictionary<(string, SummaryWindowId), double>? flat = null)
        {
            for (var s = Seq + 1; s <= through; s++) Bar(s, flat ?? Values((DepthInv, 0, 0)));
        }

        public ContractAverage[] Averages(double average, int? bar = null) => [.. ExecFixtures.Default.Select(q => new ContractAverage(q.Token, average, bar ?? Seq))];

        /// <summary>A quote update <paramref name="seconds"/> after the last bar's end; the engine's clock only moves forward.</summary>
        public void Tick(double secondsAfterBar, double? average = 500, SafetyState? safety = null, ExecFixtures.Q[]? quotes = null)
        {
            var now = End(Seq).AddSeconds(secondsAfterBar);
            var snapshots = (quotes ?? ExecFixtures.Default).Select(q => new QuoteSnapshot(q.Token, q.Bid, q.Ask, q.Qty, q.Qty, now.AddMilliseconds(-q.AgeMs), 9_000 + (++_tick), (q.Bid + q.Ask) / 2d)).ToList();
            Engine.Step(new ExecutionInput(now, Day, 1, snapshots, new VixReading(14, now.AddSeconds(-1)), average is { } a ? Averages(a) : [], safety ?? SafetyState.Healthy));
        }
    }

    static Dictionary<(string, SummaryWindowId), double> Depth(double w5, double w10) => Values((DepthInv, w5, w10));

    // ================= Item 6: futures Activity/s entry filter =================

    static Dictionary<(string, SummaryWindowId), double> WithActivity(double a5, double? a100, double depth = 1)
    {
        var v = Depth(depth, depth);
        v[("fut.activity:raw", SummaryWindowId.W5)] = a5;
        if (a100 is { } b) v[("fut.activity:raw", SummaryWindowId.W100)] = b;
        return v;
    }

    /// <summary>One entry attempt by the depth strategy at <paramref name="seq"/>: true when an order was placed, otherwise the rejection reason.</summary>
    static (bool Placed, RejectionReason? Reason, string? Detail) Attempt(int seq, double a5, double? a100)
    {
        var rig = new Rig([Load("FUT_DEPTH_L5_5_10")], ActivityEntryFilter.Default);
        for (var s = 1; s < seq; s++) rig.Bar(s, WithActivity(1_000, s >= 100 ? 1_000 : null, 0));
        rig.Bar(seq, WithActivity(a5, a100));
        var placed = rig.Of<EntryOrderPlaced>().Count == 1;
        var rej = rig.Of<EntryRejected>().LastOrDefault(r => r.Reason == RejectionReason.ActivityFilter);
        return (placed, rej?.Reason, rej?.Detail);
    }

    [Theory]
    [InlineData(130.0, true), InlineData(129.99, false), InlineData(500.0, true), InlineData(0.0, false)]
    public void ActivityFilter_BeforeOneHundredBars_OnlyTheAbsoluteFloorApplies_EqualityPasses(double a5, bool allowed)
    {
        var (placed, reason, _) = Attempt(40, a5, null);
        Assert.Equal(allowed, placed);
        Assert.Equal(allowed ? null : RejectionReason.ActivityFilter, reason);
    }

    [Theory]
    [InlineData(140.0, 200.0, true)]      // 140 == 0.70 x 200: equality passes
    [InlineData(139.99, 200.0, false)]    // relative block
    [InlineData(130.0, 100.0, true)]      // floor dominates: 0.70 x 100 = 70 < 130
    [InlineData(129.0, 100.0, false)]     // floor block even though relative would pass
    public void ActivityFilter_FromTheHundredthBar_RequiresTheFloorAndSeventyPercentOfTheBaseline(double a5, double a100, bool allowed)
    {
        var (placed, reason, detail) = Attempt(100, a5, a100);
        Assert.Equal(allowed, placed);
        if (!allowed) { Assert.Equal(RejectionReason.ActivityFilter, reason); Assert.Contains(a5.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture), detail); }
    }

    [Fact]
    public void ActivityFilter_AnUnavailableCurrentOrBaselineBlocks_ButTheBaselineIsOnlyNeededFromTheHundredthBar()
    {
        Assert.False(Attempt(100, 500, null).Placed);                       // baseline unavailable on bar 100: blocked, never bypassed
        Assert.True(Attempt(99, 500, null).Placed);                         // 99 completed bars: the baseline does not exist yet, the floor alone decides
        var rig = new Rig([Load("FUT_DEPTH_L5_5_10")], ActivityEntryFilter.Default);
        rig.Flat(30);
        rig.Bar(31, Depth(1, 1));                                           // no activity metric at all: unavailable current activity blocks
        Assert.Empty(rig.Of<EntryOrderPlaced>());
        Assert.Contains(rig.Of<EntryRejected>(), r => r.Reason == RejectionReason.ActivityFilter);
    }

    [Fact]
    public void ActivityFilter_NeverBlocksAnExit_AndBlocksTheReversalReEntry()
    {
        var rig = new Rig([Load("FUT_DEPTH_L5_5_10")], ActivityEntryFilter.Default);
        for (var s = 1; s <= 25; s++) rig.Bar(s, WithActivity(1_000, null, 0));
        rig.Bar(26, WithActivity(1_000, null, 1));
        rig.Tick(2);
        Assert.Single(rig.Of<EntryFilled>());
        rig.Bar(27, WithActivity(10, null, -1));                            // confirmed opposite signal in a dead market
        Assert.Single(rig.Of<ExitRequested>(), e => e.Reason == ExitReason.OppositeSignal);     // the exit is never filtered
        rig.Tick(2);
        Assert.Single(rig.Of<ExitFilled>());
        rig.Tick(6);
        Assert.Single(rig.Of<EntryFilled>());                               // the opposite side was NOT entered: the position is flat
        Assert.Empty(rig.Of<EntryOrderPlaced>().Where(o => o.Right == OptionRight.Put));
    }

    [Fact]
    public void ActivityFilter_APermittedEntryEvaluation_IsRecordedOnce_WithTheExactNumbers_AndABlockedOneAsARejection()
    {
        var rig = new Rig([Load("FUT_DEPTH_L5_5_10")], ActivityEntryFilter.Default);
        for (var s = 1; s <= 25; s++) rig.Bar(s, WithActivity(1_000, null, 0));
        rig.Bar(26, WithActivity(200, null, 1));
        var passed = Assert.Single(rig.Of<ActivityFilterPassed>());
        Assert.Equal("signal", passed.Path);
        Assert.Contains("200", passed.Status);
        Assert.Contains("130", passed.Status);
        for (var t = 2; t <= 40; t += 2) rig.Tick(t);                         // quote updates never re-evaluate or re-log the decision
        Assert.Single(rig.Of<ActivityFilterPassed>());
        Assert.Empty(rig.Of<EntryRejected>().Where(r => r.Reason == RejectionReason.ActivityFilter));

        var dead = new Rig([Load("FUT_DEPTH_L5_5_10")], ActivityEntryFilter.Default);
        for (var s = 1; s <= 25; s++) dead.Bar(s, WithActivity(1_000, null, 0));
        dead.Bar(26, WithActivity(50, null, 1));
        Assert.Empty(dead.Of<ActivityFilterPassed>());
        var rej = Assert.Single(dead.Of<EntryRejected>(), r => r.Reason == RejectionReason.ActivityFilter);
        Assert.Contains("50", rej.Detail);

        var off = new Rig([Load("FUT_DEPTH_L5_5_10")]);
        for (var s = 1; s <= 25; s++) off.Bar(s, WithActivity(1_000, null, 0));
        off.Bar(26, WithActivity(1, null, 1));
        Assert.Empty(off.Of<ActivityFilterPassed>());                          // a disabled filter records nothing
    }

    [Fact]
    public void ActivityFilter_AParentBoundAvg5Intent_IsRecordedOncePerIntent_NeverPerCycle()
    {
        var rig = new Rig([Load(Parent), Load(Child)], ActivityEntryFilter.Default);
        for (var s = 1; s <= 25; s++) rig.Bar(s, WithActivity(1_000, null, 0));
        rig.Bar(26, WithActivity(1_000, null, 1));
        rig.Tick(2, average: 100);                                           // the original fills; the AVG5 condition is not met
        Assert.Single(rig.Of<ActivityFilterPassed>(Child), p => p.Path == "avg5-parent");
        rig.Bar(27, WithActivity(10, null, 1), rig.Averages(100, 27));       // a dead market while the AVG5 intent waits
        for (var t = 2; t <= 60; t += 2) rig.Tick(t, average: 500);          // the Avg5 condition holds but the activity filter blocks
        Assert.Empty(rig.Of<EntryOrderPlaced>(Child));
        var rej = Assert.Single(rig.Of<EntryRejected>(Child), r => r.Reason == RejectionReason.ActivityFilter);
        Assert.NotNull(rej.IntentId);
        Assert.Single(rig.Of<ActivityFilterPassed>(Child));
    }

    // ================= Item 2: parent-bound AVG5 =================

    const string Parent = "FUT_DEPTH_L5_5_10", Child = "FUT_DEPTH_L5_5_10_AVG5";

    static Rig Pair(Action<JsonObject>? editChild = null)
    {
        var rig = new Rig([Load(Parent), Load(Child, editChild)]);
        rig.Flat(25);
        return rig;
    }

    static void OpenParent(Rig rig, int seq = 26)
    {
        rig.Bar(seq, Depth(1, 1));
        rig.Tick(2, average: 100);                                           // the parent fills; the AVG5 average (100) is BELOW the quotes' mid: the condition is not met yet
    }

    [Fact]
    public void Avg5_ImmediateQualification_EntersOnTheSelectedContract_AndRecordsThePair()
    {
        var rig = Pair();
        rig.Bar(26, Depth(1, 1));
        rig.Tick(2);                                                         // parent fills; the average (500) is above the mid: the AVG5 order is placed in the same cycle
        Assert.Single(rig.Of<EntryFilled>(Parent));
        Assert.Single(rig.Of<EntryOrderPlaced>(Child));
        rig.Tick(6);
        var paired = Assert.Single(rig.Of<Avg5ParentPaired>(Child));
        var parentFill = Assert.Single(rig.Of<EntryFilled>(Parent));
        Assert.Equal(parentFill.PositionId, paired.ParentTradeId);
        Assert.Equal(Parent, paired.ParentStrategyId);
        Assert.Equal(OptionRight.Call, paired.ParentRight);
        Assert.Equal(OptionRight.Call, Assert.Single(rig.Of<EntryFilled>(Child)).Right);          // the original's direction is retained
        Assert.InRange(paired.Strike, 1, 1_000_000);
        Assert.InRange(paired.EntryDelaySeconds, 0, 60);
    }

    [Fact]
    public void Avg5_DelayedQualification_HasNoTimeout_ThenEntersOnceTheConditionHolds()
    {
        var rig = Pair();
        OpenParent(rig);
        Assert.Single(rig.Of<EntryFilled>(Parent));
        Assert.Empty(rig.Of<EntryOrderPlaced>(Child));
        Assert.True(rig.Engine.Runtimes.Single(r => r.StrategyId == Child).HasPendingEntry);
        // ten minutes of quotes, far beyond the former 60-second validity: still waiting, nothing cancelled, nothing placed
        for (var s = 20; s <= 600; s += 20) rig.Tick(s, average: 100);
        Assert.Empty(rig.Of<EntryIntentCancelled>(Child));
        Assert.Empty(rig.Of<EntryOrderPlaced>(Child));
        Assert.True(rig.Engine.Runtimes.Single(r => r.StrategyId == Child).HasPendingEntry);
        rig.Tick(610, average: 500);                                         // the average rises above the contract's mid
        Assert.Single(rig.Of<EntryOrderPlaced>(Child));
        rig.Tick(620, average: 500);
        Assert.Single(rig.Of<Avg5ParentPaired>(Child));
    }

    [Fact]
    public void Avg5_NeverQualifies_AndTheParentClosing_CancelsTheEligibility_WithNoLaterEntry()
    {
        var rig = Pair();
        OpenParent(rig);
        rig.Bar(27, Depth(-1, -1), rig.Averages(100, 27));                     // the original reverses: its trade closes
        Assert.Single(rig.Of<EntryIntentCancelled>(Child), c => c.Right == OptionRight.Call);
        rig.Tick(2, average: 500);
        rig.Tick(10, average: 500);
        Assert.Empty(rig.Of<EntryFilled>(Child).Where(f => f.Right == OptionRight.Call));        // never entered on the closed original
        Assert.Empty(rig.Of<Avg5ParentPaired>(Child).Where(p => p.ParentRight == OptionRight.Call));
    }

    [Fact]
    public void Avg5_TheParentClosing_ExitsThePairedPosition_OnItsOwnContractAndQuote_ThenThePutTradeGetsItsOwnEligibility()
    {
        var rig = Pair();
        rig.Bar(26, Depth(1, 1));
        rig.Tick(2); rig.Tick(6);
        var pair = Assert.Single(rig.Of<Avg5ParentPaired>(Child));
        rig.Bar(27, Depth(-1, -1), rig.Averages(500, 27));                     // confirmed opposite signal: the original exits (and later enters the put)
        Assert.Single(rig.Of<ExitRequested>(Parent), e => e.Reason == ExitReason.OppositeSignal);
        var exit = Assert.Single(rig.Of<ExitRequested>(Child));
        Assert.Equal(ExitReason.ParentClosed, exit.Reason);                  // synchronized in the same input, not waiting for the parent's fill
        Assert.Equal(pair.PositionId, exit.PositionId);
        rig.Tick(2); rig.Tick(6); rig.Tick(10); rig.Tick(14);
        Assert.All(rig.Of<ExitFilled>(Child), f => Assert.Equal(pair.PositionId, f.PositionId));
        Assert.Single(rig.Of<ExitFilled>(Child));
        // the reversal opened a put original: it has its OWN eligibility and its own AVG5 entry (successive trades, one pair each)
        var paired = rig.Of<Avg5ParentPaired>(Child);
        Assert.Equal(2, paired.Count);
        Assert.NotEqual(paired[0].ParentTradeId, paired[1].ParentTradeId);
        Assert.Equal(OptionRight.Put, paired[1].ParentRight);
        Assert.Equal(OptionRight.Put, rig.Of<EntryFilled>(Child)[1].Right);
    }

    [Fact]
    public void Avg5_AtMostOneEntryPerParentTrade_EvenAfterAnIndependentExit_AndAfterRepeatedCycles()
    {
        // the AVG5 variant is given an independent exit (hold 1 bar): it leaves while the original is still active and must not re-enter for the same original
        var rig = Pair(o => o["exits"] = JsonNode.Parse("""{ "maxHoldBars": 1 }"""));
        rig.Bar(26, Depth(1, 1));
        rig.Tick(2); rig.Tick(6);
        Assert.Single(rig.Of<EntryFilled>(Child));
        rig.Bar(27, Depth(1, 1), rig.Averages(500, 27));
        rig.Bar(28, Depth(1, 1), rig.Averages(500, 28));
        for (var t = 2; t <= 40; t += 4) rig.Tick(t);
        Assert.Single(rig.Of<ExitRequested>(Child), e => e.Reason == ExitReason.MaxHold);
        Assert.Single(rig.Of<EntryFilled>(Child));                           // exactly one AVG5 entry for the one original trade
        Assert.Single(rig.Of<EntryFilled>(Parent));
        Assert.Single(rig.Of<Avg5ParentPaired>(Child));
    }

    [Fact]
    public void Avg5_ARaceBetweenTheFillAndTheParentClosing_NeverLeavesAnUnpairedPosition()
    {
        var rig = Pair();
        rig.Bar(26, Depth(1, 1));
        rig.Tick(2);                                                         // the AVG5 order is placed but not yet filled
        Assert.Single(rig.Of<EntryOrderPlaced>(Child));
        rig.Bar(27, Depth(-1, -1), rig.Averages(500, 27));                     // the original closes before the AVG5 fill
        Assert.Empty(rig.Of<EntryFilled>(Child).Where(f => f.Right == OptionRight.Call));
        Assert.Single(rig.Of<EntryRejected>(Child), r => r.Reason == RejectionReason.ParentNotActive);
        rig.Tick(6); rig.Tick(10);
        Assert.DoesNotContain(rig.Of<EntryFilled>(Child), f => f.Right == OptionRight.Call);
    }

    [Fact]
    public void Avg5_AMandatoryProtectiveExit_StillWorksOnThePairedPosition_AndIsNotOverriddenByTheParent()
    {
        var rig = Pair();
        rig.Bar(26, Depth(1, 1));
        rig.Tick(2); rig.Tick(6);
        Assert.Single(rig.Of<EntryFilled>(Child));
        rig.Tick(10, safety: new SafetyState(Flatten: "observer heartbeat is stale"));
        Assert.Contains(rig.Of<ExitRequested>(Child), e => e.Reason == ExitReason.Protective);
        Assert.Contains(rig.Of<ExitRequested>(Parent), e => e.Reason == ExitReason.Protective);
    }

    [Fact]
    public void Avg5_ABoundVariantWithoutItsOriginal_FailsClosedAtActivation_AndNeverEntersOnItsOwnSignal()
    {
        var engine = new PaperEngine([Load(Child)], ExecFixtures.Options());
        Assert.Empty(engine.Runtimes);
        Assert.Equal(ActivationFailureKind.MissingParent, Assert.Single(engine.ActivationFailures).Kind);
    }

    [Fact]
    public void Avg5_TheRestartReplay_ReproducesThePairingAndTheConsumedState()
    {
        // two engines fed the identical input sequence end in the identical ledger: the pairing is derived from the replayed original's state, not from anything outside the journal
        List<PaperEvent> Run()
        {
            var rig = Pair();
            rig.Bar(26, Depth(1, 1)); rig.Tick(2); rig.Tick(6);
            rig.Bar(27, Depth(1, 1), rig.Averages(500, 27)); rig.Tick(4);
            rig.Bar(28, Depth(-1, -1), rig.Averages(500, 28)); rig.Tick(2); rig.Tick(6); rig.Tick(10);
            return [.. rig.Engine.Events];
        }

        var a = Run();
        var b = Run();
        Assert.Equal(a.Select(e => (e.EventId, e.Kind)), b.Select(e => (e.EventId, e.Kind)));
        Assert.Contains(a, e => e is Avg5ParentPaired);
    }

    // ================= Execution:EntryNotBefore (the service starts at 09:25; no entry before 09:30 IST) =================

    static TimeOnly IstOfBar(int seq) => TimeOnly.FromTimeSpan((End(seq) + TimeSpan.FromHours(5.5)).TimeOfDay);

    /// <summary>The two newly introduced families: a bullish frame that makes the original signal a call, and the neutral frame.</summary>
    static (Dictionary<(string, SummaryWindowId), double> Bull, Dictionary<(string, SummaryWindowId), double> Flat) Family(string parent) =>
        parent == "FUT_DEPTH_L5_5_10"
            ? (Depth(1, 1), Values((DepthInv, 0, 0)))
            : (NineFamilies(9), NineFamilies(9).ToDictionary(kv => kv.Key, _ => 0d));

    public static TheoryData<string> NewFamilies => new() { "FUT_DEPTH_L5_5_10", "FUT_OPT_VOTE_7_OF_9" };

    [Theory]
    [MemberData(nameof(NewFamilies))]
    public void MorningGate_APendingOrderRestoredBeforeTheGate_NeverFills_AndEntriesResumeAfterIt(string parent)
    {
        var (bull, flat) = Family(parent);
        var rig = new Rig([Load(parent)]);
        rig.Flat(25, flat);
        rig.Bar(26, bull);                                                   // 09:56 IST: the order is placed (no gate was in force when it was)
        Assert.True(rig.Engine.Runtimes.Single().HasPendingEntry);
        Assert.Empty(rig.Of<EntryFilled>());
        rig.SetGate(IstOfBar(26).AddMinutes(1));                             // the gate is in force from the next minute: the restored order must be consumed, never filled
        rig.Tick(2);
        Assert.Empty(rig.Of<EntryFilled>());
        Assert.False(rig.Engine.Runtimes.Single().HasPendingEntry);
        Assert.Contains(rig.Of<EntryRejected>(), r => r.Reason == RejectionReason.OutsideEntryWindow);
        rig.Tick(30);
        Assert.Empty(rig.Of<EntryFilled>());
        rig.Bar(27, flat);                                                   // 09:57 = the gate: a fresh signal is allowed again
        rig.Bar(28, bull);
        rig.Tick(2);
        Assert.Single(rig.Of<EntryFilled>());
    }

    [Theory]
    [MemberData(nameof(NewFamilies))]
    public void MorningGate_NoIntentOrderOrFillBeforeIt_AndAnEntryAtExactlyTheGateIsAllowed(string parent)
    {
        var (bull, flat) = Family(parent);
        var before = new Rig([Load(parent)], entryNotBefore: IstOfBar(27));  // bar 26 ends one minute before the gate
        before.Flat(25, flat);
        before.Bar(26, bull);
        before.Tick(2);
        Assert.Empty(before.Of<EntryOrderPlaced>());
        Assert.Empty(before.Of<EntryFilled>());
        Assert.False(before.Engine.Runtimes.Single().HasPendingEntry);

        var exact = new Rig([Load(parent)], entryNotBefore: IstOfBar(26));   // bar 26 ends exactly at the gate
        exact.Flat(25, flat);
        exact.Bar(26, bull);
        exact.Tick(2);
        Assert.Single(exact.Of<EntryFilled>());
    }

    [Theory]
    [MemberData(nameof(NewFamilies))]
    public void MorningGate_ParentBoundAvg5_CannotBypassIt_BeforeOrAfterTheParentOpens(string parent)
    {
        var child = parent + "_AVG5";
        var (bull, flat) = Family(parent);

        // the original cannot open before the gate, so no AVG5 eligibility or order exists either
        var closed = new Rig([Load(parent), Load(child)], entryNotBefore: IstOfBar(27));
        closed.Flat(25, flat);
        closed.Bar(26, bull);
        closed.Tick(2);
        Assert.Empty(closed.Of<EntryFilled>());
        Assert.Empty(closed.Of<EntryOrderPlaced>(child));
        Assert.False(closed.Engine.Runtimes.Single(r => r.StrategyId == child).HasPendingEntry);

        // an Avg5 eligibility that already exists (restored) is consumed once the gate is in force: it never places an order or pairs, though the average now qualifies
        var rig = new Rig([Load(parent), Load(child)]);
        rig.Flat(25, flat);
        rig.Bar(26, bull);
        rig.Tick(2, average: 100);                                           // the original fills; the AVG5 condition is not met: it waits
        Assert.Single(rig.Of<EntryFilled>(parent));
        Assert.True(rig.Engine.Runtimes.Single(r => r.StrategyId == child).HasPendingEntry);
        rig.SetGate(IstOfBar(26).AddMinutes(5));
        rig.Tick(20, average: 500);                                          // would qualify and place an order
        Assert.Empty(rig.Of<EntryOrderPlaced>(child));
        Assert.Empty(rig.Of<Avg5ParentPaired>(child));
        Assert.Empty(rig.Of<EntryFilled>(child));
        Assert.False(rig.Engine.Runtimes.Single(r => r.StrategyId == child).HasPendingEntry);
        Assert.Single(rig.Of<EntryIntentCancelled>(child));
        Assert.Single(rig.Of<EntryFilled>(parent));                          // the open original is untouched
    }

    [Theory]
    [MemberData(nameof(NewFamilies))]
    public void MorningGate_NeverBlocksAnExit_AnOpenPositionIsStillClosedByAProtectiveFlatten(string parent)
    {
        var (bull, flat) = Family(parent);
        var rig = new Rig([Load(parent)]);
        rig.Flat(25, flat);
        rig.Bar(26, bull);
        rig.Tick(2);
        Assert.Single(rig.Of<EntryFilled>());
        rig.SetGate(IstOfBar(26).AddHours(1));                               // far in the future: every entry is blocked, exits are not
        rig.Tick(10, safety: new SafetyState(Flatten: "protective test"));
        Assert.Single(rig.Of<ExitRequested>(), e => e.Reason == ExitReason.Protective);
        rig.Tick(12, safety: new SafetyState(Flatten: "protective test"));
        Assert.Single(rig.Of<ExitFilled>());
    }
}
