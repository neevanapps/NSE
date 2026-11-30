using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Services;
using NiftySignal.ExecutionService;
using NiftySignal.PaperEngineV2.Core.Frames;
using NiftySignal.PaperEngineV2.Data;
using NiftySignal.PaperEngineV2.Execution;
using NiftySignal.Tests.Trading.Data;
using Run = NiftySignal.Tests.PaperEngineV2.ObserverFreshnessCoordinatorTests.Run;
using ExitReason = NiftySignal.PaperEngineV2.Execution.ExitReason;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>The protective processing-lag limit: the pure gate.</summary>
public class ProcessingLagPolicyTests
{
    static readonly DateTimeOffset Now = FrameFixtures.End(10);
    static readonly ExecutionServiceOptions Defaults = new();

    static ProtectionContext Context(double? waitingAge = null, double? barAge = null, double readAge = 0, bool open = true, TimeOnly? ist = null, double beatAge = 1,
        AdaptiveRuntimeStatus status = AdaptiveRuntimeStatus.Live) => new(
        Now, ist ?? new TimeOnly(11, 0), new ObserverState(true, status, Now.AddSeconds(-beatAge), false, Now.AddSeconds(-100), 10), open, TimeSpan.Zero, Now.AddSeconds(-1), true, null,
        waitingAge is { } w ? Now.AddSeconds(-w) : null, Now.AddSeconds(-600), barAge is not null, Now.AddSeconds(-readAge), barAge is { } b ? Now.AddSeconds(-b) : null);

    static SafetyState Of(ProtectionContext c, ExecutionServiceOptions? o = null) => ProtectionPolicy.Evaluate(c, o ?? Defaults);

    static bool Lag(SafetyState s) => s.Flatten?.StartsWith(SafetyState.ProcessingLagPrefix, StringComparison.Ordinal) == true;

    [Theory]
    [InlineData(4.9, false, false)] [InlineData(5.1, true, false)] [InlineData(29.9, true, false)] [InlineData(30, true, true)] [InlineData(90, true, true)]
    public void Entries_AreBlockedAboveFiveSeconds_AndPositionsExitFromThirty(double waiting, bool blocked, bool flatten)
    {
        var s = Of(Context(waiting));
        Assert.Equal(blocked, s.EntryBlock is not null);
        Assert.Equal(flatten, Lag(s));
        Assert.Equal(flatten, s.Invalidate is not null);
    }

    [Fact]
    public void ABarThatCannotBeEvaluated_CountsFromWhenItStartedWaiting()
    {
        Assert.False(Lag(Of(Context(barAge: 29))));
        Assert.True(Lag(Of(Context(barAge: 30))));
    }

    [Fact]
    public void NothingWaiting_IsNeverALag_HoweverOldTheWatermark() => Assert.Equal(SafetyState.Healthy, Of(Context()));

    [Fact]
    public void ASlowCycleOfExecution_IsNotCountedAgainstTheObserver()
    {
        var s = Of(Context(waitingAge: 40, readAge: 38));
        Assert.False(Lag(s));
        Assert.NotNull(s.EntryBlock);                  // entries stay blocked, as before
    }

    [Fact]
    public void ExistingProtections_KeepTheirOwnReason()
    {
        Assert.Equal("observer heartbeat is stale", Of(Context(40, beatAge: 31)).Flatten);
        Assert.Equal("observer state is Degraded", Of(Context(40, status: AdaptiveRuntimeStatus.Degraded)).Flatten);
        Assert.Equal("observer state is RecoveryFailed", Of(Context(40, status: AdaptiveRuntimeStatus.RecoveryFailed)).Flatten);
        Assert.True(Lag(Of(Context(40, status: AdaptiveRuntimeStatus.Rebuilding))));
    }

    [Fact]
    public void OutsideTheSession_ItAppliesOnlyWhileAPositionIsHeld_AndNeverAfterTheClose()
    {
        Assert.False(Lag(Of(Context(40, open: false, ist: new TimeOnly(9, 19)))));
        Assert.True(Lag(Of(Context(40, ist: new TimeOnly(9, 19)))));
        Assert.True(Lag(Of(Context(40, open: false, ist: new TimeOnly(9, 20)))));
        Assert.False(Lag(Of(Context(40, ist: new TimeOnly(15, 30)))));
    }

    [Fact]
    public void TheLimitIsConfigurable_AndValidated()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), Defaults.ProtectiveProcessingLag);
        var sixty = Defaults with { ProtectiveProcessingLag = TimeSpan.FromSeconds(60) };
        Assert.False(Lag(Of(Context(45), sixty)));
        Assert.True(Lag(Of(Context(60), sixty)));
        foreach (var bad in new[] { 0, 5, 301 })
            Assert.Contains((Defaults with { ProtectiveProcessingLag = TimeSpan.FromSeconds(bad) }).Validate(), e => e.Contains("ProtectiveProcessingLagSeconds"));
    }

    [Fact]
    public void OnlyALagExit_CarriesADetailInTheLedger_SoEarlierRowsAreUnchanged()
    {
        var decision = new DecisionKey(Now, 1);
        var plain = new ExitRequested("e", "s", "h", 1, Now, "p", ExitReason.Protective, decision);
        Assert.DoesNotContain("Detail", EventSerializer.Serialize(plain));
        var lag = plain with { Detail = SafetyState.ProcessingLagPrefix + " the protective limit of 30 s" };
        var back = Assert.IsType<ExitRequested>(EventSerializer.Deserialize("ExitRequested", EventSerializer.Serialize(lag)));
        Assert.Equal(lag.Detail, back.Detail);
        Assert.Equal("Protective (processing lag)", ExitLabel.Of(back.Reason, back.Detail));
        Assert.Equal("Protective", ExitLabel.Of(plain.Reason, plain.Detail));
        Assert.Equal("OppositeSignal", ExitLabel.Of(ExitReason.OppositeSignal, null));
    }
}

/// <summary>
/// The limit through the coordinator on a real PostgreSQL ledger with the four shipped strategies and open paper positions (skipped without <c>NSE_TRADING_TEST_DB</c>). No new completed bar is needed anywhere:
/// every step is a timer cycle.
/// </summary>
[Collection("PostgresTradingTests")]
public class ProcessingLagProtectionTests
{
    public static TheoryData<string> All => ObserverFreshnessCoordinatorTests.All;

    static bool IsLag(string? text) => text?.StartsWith(SafetyState.ProcessingLagPrefix, StringComparison.Ordinal) == true;
    static PositionView Position(Run run) => run.C.Engine!.Runtimes.Single().Positions().First();

    /// <summary>One cycle in which only what the test sets about the Observer changes (the heartbeat is not refreshed unless asked).</summary>
    static async Task CycleAsync(Run run, bool beat, bool progress, bool quotes = true)
    {
        run.Rig.Advance(1);
        if (beat) run.Rig.Feed.Observer = run.Rig.Feed.Observer with { HeartbeatUtc = run.Rig.Clock.Now };
        if (progress) run.Progress();
        if (quotes) { run.Rig.Feed.Quote("CE26000", 125, 126, run.Rig.Clock.Now.AddMilliseconds(-50)); run.Rig.Feed.Quote("PE26000", 125, 126, run.Rig.Clock.Now.AddMilliseconds(-50)); }
        await run.C.RunCycleAsync(default);
    }

    [PostgresTheory]
    [MemberData(nameof(All))]
    public async Task FreshHeartbeat_BelowFive_Nothing_AboveFive_Blocks_AtThirty_ExitsOnce_OnALaterQuote(string id)
    {
        await using var run = await Run.StartAsync(id);
        await run.HoldCallAsync();

        await run.AdvanceAsync(5, progress: false);                    // oldest waiting tick: about 4 s
        Assert.Null(run.Block);
        Assert.Empty(run.Of<ExitRequested>());

        await run.AdvanceAsync(3, progress: false);                    // about 7 s
        Assert.StartsWith(ProtectionPolicy.ProcessingPrefix, run.Block);
        Assert.Empty(run.Of<ExitRequested>());

        await run.AdvanceAsync(22, progress: false);                   // about 29 s
        Assert.Empty(run.Of<ExitRequested>());
        await run.AdvanceAsync(1, progress: false);                    // about 30 s
        var requested = Assert.Single(run.Of<ExitRequested>());
        Assert.Equal(ExitReason.Protective, requested.Reason);
        Assert.True(IsLag(requested.Detail), requested.Detail);
        Assert.Empty(run.Of<ExitFilled>());                            // never on the quote of the deciding cycle
        Assert.Equal("Protecting", run.C.Snapshot!.Status);
        Assert.Contains(run.Alerts.Active, a => IsLag(a) && a.Contains("entries are blocked"));
        await run.Alerts.FlushAsync(default);
        Assert.Contains(run.Rig.Telegram.Sent, m => m.Contains(SafetyState.ProcessingLagPrefix));

        await run.AdvanceAsync(40, progress: false);                   // beyond 60 s: nothing is repeated
        Assert.Single(run.Of<ExitRequested>());
        var filled = Assert.Single(run.Of<ExitFilled>());
        Assert.True(filled.QuoteAvailableAt > requested.Decision.AvailableAt);
        Assert.Equal(requested.Detail, filled.Detail);
        Assert.Equal(1L, await run.Rig.CountAsync("pev2_events", "kind = 'ExitRequested'"));
        Assert.Equal(1L, await run.Rig.CountAsync("pev2_events", "kind = 'ExitFilled'"));
        Assert.Equal("Protective (processing lag)", ExitLabel.Of(Position(run).ExitReason!.Value, Position(run).ExitDetail));
    }

    [PostgresTheory]
    [MemberData(nameof(All))]
    public async Task WithoutAnExecutableQuote_TheExitStaysPending_AndProcessingRecoveryDoesNotWithdrawIt(string id)
    {
        await using var run = await Run.StartAsync(id);
        await run.HoldCallAsync();
        await run.AdvanceAsync(65, progress: false, call: false);
        Assert.Single(run.Of<ExitRequested>());
        Assert.Empty(run.Of<ExitFilled>());                            // no fill is invented
        Assert.Equal(PositionState.ExitPending, Position(run).State);
        Assert.Contains(run.Alerts.Active, a => a.Contains("NOT filled"));

        await run.AdvanceAsync(3, call: false);                        // the Observer catches up, the call still has no quote
        Assert.DoesNotContain(run.Alerts.Active, a => IsLag(a));
        Assert.Equal(PositionState.ExitPending, Position(run).State);

        await run.AdvanceAsync(2);
        Assert.Single(run.Of<ExitRequested>());
        Assert.Single(run.Of<ExitFilled>());
    }

    [PostgresTheory]
    [MemberData(nameof(All))]
    public async Task AfterRecovery_ABacklogBarOpensNothing(string id)
    {
        await using var run = await Run.StartAsync(id);
        await run.HoldCallAsync();
        await run.AdvanceAsync(40, progress: false);
        Assert.Single(run.Of<ExitFilled>());
        var orders = run.Of<EntryOrderPlaced>().Count;

        run.Rig.Clock.Now = FrameFixtures.End(26).AddSeconds(60);       // bar 26 arrives a minute after it ended
        run.Rig.Feed.Bars[26] = ObserverFreshnessCoordinatorTests.Frame(26, 1);
        await run.CycleAsync();
        await run.PullbackAsync(3);
        Assert.Equal(orders, run.Of<EntryOrderPlaced>().Count);
        Assert.Single(run.Of<EntryFilled>());
    }

    [PostgresTheory]
    [MemberData(nameof(All))]
    public async Task APendingEntry_IsConsumedByTheLimit_AndIsNotRevived(string id)
    {
        await using var run = await Run.StartAsync(id);
        await run.BarAsync(25, 1);                                     // an order or a waiting 5-bar-average intent, nothing filled
        Assert.Empty(run.Of<EntryFilled>());
        run.Rig.Feed.Average = _ => 118d;
        await run.AdvanceAsync(35, progress: false, call: false, put: true);
        Assert.False(run.Pending);
        Assert.Empty(run.Of<EntryFilled>());
        await run.PullbackAsync(5);
        Assert.Empty(run.Of<EntryFilled>());
    }

    [PostgresTheory]
    [MemberData(nameof(All))]
    public async Task FreshHeartbeatDuringRecovery_HoldsWhileCurrent_AndExitsAtTheLimit(string id)
    {
        await using var run = await Run.StartAsync(id);
        await run.HoldCallAsync();
        run.Rig.Feed.Observer = run.Rig.Feed.Observer with { Status = AdaptiveRuntimeStatus.Rebuilding };
        await run.AdvanceAsync(10, progress: false);
        Assert.Contains("Rebuilding", run.Block);
        Assert.Empty(run.Of<ExitRequested>());
        await run.AdvanceAsync(25, progress: false);                   // the heartbeat is fresh in every cycle
        Assert.True(IsLag(Assert.Single(run.Of<ExitRequested>()).Detail));
    }

    [PostgresTheory]
    [MemberData(nameof(All))]
    public async Task AStaleHeartbeat_WithCurrentData_ExitsAsBefore_WithoutTheLagDetail(string id)
    {
        await using var run = await Run.StartAsync(id);
        await run.HoldCallAsync();
        for (var i = 0; i < 30; i++) await CycleAsync(run, beat: false, progress: true);
        Assert.Empty(run.Of<ExitRequested>());
        for (var i = 0; i < 3; i++) await CycleAsync(run, beat: false, progress: true);
        var requested = Assert.Single(run.Of<ExitRequested>());
        Assert.Equal(ExitReason.Protective, requested.Reason);
        Assert.Null(requested.Detail);
        Assert.Single(run.Of<ExitFilled>());
    }

    [PostgresTheory]
    [InlineData(AdaptiveRuntimeStatus.Degraded)]
    [InlineData(AdaptiveRuntimeStatus.RecoveryFailed)]
    public async Task DegradedAndRecoveryFailed_ExitAtOnce_AsBefore_AndALaterLagAddsNothing(AdaptiveRuntimeStatus status)
    {
        await using var run = await Run.StartAsync("TOTAL_VOTE_5_OF_6");
        await run.HoldCallAsync();
        run.Rig.Feed.Observer = run.Rig.Feed.Observer with { Status = status };
        await run.AdvanceAsync(1, progress: false, call: false);
        Assert.Null(Assert.Single(run.Of<ExitRequested>()).Detail);    // the existing pending protective exit
        await run.AdvanceAsync(40, progress: false, call: false);
        run.Rig.Feed.Observer = run.Rig.Feed.Observer with { Status = AdaptiveRuntimeStatus.Live };
        await run.AdvanceAsync(2, progress: false);                    // only the lag remains
        Assert.Null(Assert.Single(run.Of<ExitRequested>()).Detail);
        Assert.Null(Assert.Single(run.Of<ExitFilled>()).Detail);
    }

    [PostgresTheory]
    [MemberData(nameof(All))]
    public async Task APendingStrategyExit_KeepsItsReason_AndTheReversalIntentIsConsumed(string id)
    {
        await using var run = await Run.StartAsync(id);
        await run.HoldCallAsync();
        run.Rig.Feed.Average = _ => 140d;
        await run.BarAsync(26, -1);                                    // opposite signal
        await run.AdvanceAsync(35, progress: false, call: false);
        Assert.Equal(ExitReason.OppositeSignal, Assert.Single(run.Of<ExitRequested>()).Reason);
        Assert.False(run.Pending);
        await run.AdvanceAsync(3);
        Assert.Equal(ExitReason.OppositeSignal, Assert.Single(run.Of<ExitFilled>()).Reason);
        Assert.Single(run.Of<EntryFilled>());
    }

    [PostgresTheory]
    [MemberData(nameof(All))]
    public async Task APartiallyExitedPosition_ExitsExactlyTheRemainder(string id)
    {
        await using var run = await Run.StartAsync(id);
        await run.HoldCallAsync();
        var whole = Position(run).RemainingQuantity;
        await run.AdvanceAsync(4, bid: 190, ask: 191);
        var partial = Assert.Single(run.Of<PartialExitFilled>());
        Assert.True(partial.RemainingQuantity > 0 && partial.RemainingQuantity < whole);

        await run.AdvanceAsync(40, progress: false);
        Assert.Single(run.Of<PartialExitFilled>());
        var final = Assert.Single(run.Of<ExitFilled>());
        Assert.Equal(partial.RemainingQuantity, final.Quantity);
        Assert.True(IsLag(final.Detail));
        Assert.Equal(PositionState.Closed, Position(run).State);
    }

    [PostgresTheory]
    [MemberData(nameof(All))]
    public async Task SlowBarFormationAndAQuietMarket_AreNotALag(string id)
    {
        await using var run = await Run.StartAsync(id);
        await run.HoldCallAsync();
        await run.AdvanceAsync(300);                                   // no new bar for five minutes, ticks processed
        await run.AdvanceAsync(60, progress: false, call: false, put: false);       // then no tick at all and a watermark that does not move
        Assert.Empty(run.Of<ExitRequested>());
        Assert.DoesNotContain(run.Alerts.Active, a => IsLag(a));
    }

    [PostgresTheory]
    [MemberData(nameof(All))]
    public async Task ACompletedBarThatIsNeverPublished_ExitsAtTheLimit(string id)
    {
        await using var run = await Run.StartAsync(id);
        await run.HoldCallAsync();
        var stuck = run.Rig.Feed.Bars.Keys.Max() + 1;
        for (var i = 0; i < 33; i++)
        {
            run.Rig.Advance(1);
            run.Rig.Feed.Observer = run.Rig.Feed.Observer with { ProcessedThroughUtc = run.Rig.Clock.Now.AddMilliseconds(-20), LastCompletedBarSeq = stuck };
            await run.CycleAsync(progress: false);
            if (i < 29) Assert.Empty(run.Of<ExitRequested>());
        }

        Assert.True(IsLag(Assert.Single(run.Of<ExitRequested>()).Detail));
        Assert.Single(run.Of<ExitFilled>());
    }

    [PostgresTheory]
    [MemberData(nameof(All))]
    public async Task ARestartAfterALagExit_ReplaysToTheSameLedger_AndTheDashboardNamesIt(string id)
    {
        await using var run = await Run.StartAsync(id);
        await run.HoldCallAsync();
        await run.AdvanceAsync(40, progress: false);
        Assert.Single(run.Of<ExitFilled>());
        var events = await run.Rig.CountAsync("pev2_events");

        var shown = PaperPositionsProjection.Build(run.Rig.Clock.Now, await new ExecutionStore(run.Rig.Db).ReadStateAsync(default), V2LiveMarksView.Unavailable(default, "", FrameFixtures.Day, run.Rig.Clock.Now), TimeSpan.FromSeconds(30));
        Assert.Equal("Protective (processing lag)", Assert.Single(shown.Closed).LastExit);

        await run.C.DisposeAsync();
        var (second, _) = run.Rig.New(strategies: [ObserverFreshnessCoordinatorTests.Shipped(id)]);
        run.Rig.Advance(2);
        run.Progress();
        run.Rig.Feed.Observer = run.Rig.Feed.Observer with { HeartbeatUtc = run.Rig.Clock.Now };
        await second.RunCycleAsync(default);
        Assert.True(second.Snapshot!.Reconciled, string.Join("; ", second.Snapshot.Conditions));
        Assert.Equal(events, await run.Rig.CountAsync("pev2_events"));
    }
}
