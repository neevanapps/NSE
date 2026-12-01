using NiftySignal.ExecutionService;
using NiftySignal.PaperEngineV2.Execution;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>The market-data integrity gate on synthetic receive times: what counts as an interruption, which bars are affected, and how silence is measured.</summary>
public class FeedIntegrityGateTests
{
    static readonly DateTimeOffset T0 = FrameFixtures.T0;        // 09:30:00 IST
    const string Ce = "CE26000", Pe = "PE26000";

    static DateTimeOffset S(double seconds) => T0.AddSeconds(seconds);

    /// <summary>A gate fed second by second; each stream can be switched off.</summary>
    sealed class Feed
    {
        public ManualClock Clock { get; }
        public FeedIntegrityGate Gate { get; }
        public bool Future = true, Call = true, Put = true;
        double _at;

        public Feed(ExecutionServiceOptions? options = null)
        {
            Clock = new ManualClock(T0);
            Gate = new FeedIntegrityGate(options ?? new ExecutionServiceOptions(), Clock);
            Gate.Reset(T0);
            Tick();
        }

        void Tick(params FeedDisconnect[] disconnects)
        {
            var receipts = new List<TickReceipt>();
            if (Future) receipts.Add(new TickReceipt("FUT", Clock.Now, true));
            if (Call) receipts.Add(new TickReceipt(Ce, Clock.Now, false));
            if (Put) receipts.Add(new TickReceipt(Pe, Clock.Now, false));
            Gate.Observe(receipts, disconnects);
        }

        /// <summary>Advances to <paramref name="seconds"/> after the start in one-second cycles, acknowledging each verdict as the coordinator does.</summary>
        public Feed To(double seconds)
        {
            while (_at < seconds)
            {
                Gate.Acknowledge();
                _at = Math.Min(seconds, _at + 1);
                Clock.Now = S(_at);
                Tick();
            }

            return this;
        }

        public string? Interruption => Gate.Health().Interruption;
        public string? Protective => Gate.Health().ProtectiveInterruption;
        public string? Bar(double from, double to, params string[] tokens) => Gate.ContaminationOf(S(from), S(to), tokens);
    }

    [Fact]
    public void AContinuousFeed_IsHealthy_AndItsBarsAreClean()
    {
        var f = new Feed().To(120);
        Assert.Equal(FeedHealth.Healthy, f.Gate.Health());
        Assert.Null(f.Bar(0, 60, Ce, Pe));
        Assert.Null(f.Bar(60, 120, Ce, Pe));
        Assert.Empty(f.Gate.Unheard([Ce, Pe]));
    }

    [Fact]
    public void FuturesSilence_IsDetected_WhileOptionsKeepUpdating()
    {
        var f = new Feed().To(30);
        f.Future = false;
        f.To(39);
        Assert.Null(f.Interruption);                                  // 9 s since the last future tick
        f.To(40);
        Assert.Contains("no futures data", f.Interruption);
        Assert.Null(f.Protective);
        Assert.Contains("futures data gap", f.Bar(25, 40, Ce));
        f.To(60);
        Assert.StartsWith(SafetyState.InterruptionPrefix, f.Protective);      // 30 s, found by the clock alone
    }

    [Fact]
    public void OptionOnlySilence_IsDetected_WhileTheFutureKeepsUpdating()
    {
        var f = new Feed().To(30);
        f.Call = f.Put = false;
        f.To(40);
        Assert.Contains("no option data", f.Interruption);
        Assert.Contains("option data gap", f.Bar(20, 40));
        f.To(60);
        Assert.NotNull(f.Protective);
        f.Call = f.Put = true;
        f.To(61);
        Assert.NotNull(f.Interruption);                               // the gap is announced once more in the cycle that sees the data again
        Assert.Null(f.Protective);
        f.To(62);
        Assert.Null(f.Interruption);
        Assert.Contains("option data gap", f.Bar(60, 90));            // the bar that holds the catch-up
        f.To(90);
        Assert.Null(f.Bar(63, 90, Ce, Pe));                           // starts after the settle time
    }

    [Fact]
    public void OneSilentContract_AffectsOnlyBarsThatRequireIt_AndIsNeverAnInterruption()
    {
        var f = new Feed().To(30);
        f.Put = false;
        f.To(120);
        Assert.Null(f.Interruption);
        Assert.Null(f.Protective);
        Assert.Null(f.Bar(60, 120, Ce));
        Assert.Contains($"required contract {Pe}", f.Bar(60, 120, Ce, Pe));
        Assert.Equal([Pe], f.Gate.Unheard([Ce, Pe]));
        f.Put = true;
        f.To(180);
        Assert.Contains($"required contract {Pe}", f.Bar(110, 130, Pe));      // the finished gap stays on the bars it touched
        Assert.Null(f.Bar(123, 180, Ce, Pe));
    }

    [Fact]
    public void TheContractRule_CanBeSwitchedOff()
    {
        var f = new Feed(new ExecutionServiceOptions { BasketContractSilence = TimeSpan.Zero }).To(30);
        f.Put = false;
        f.To(120);
        Assert.Null(f.Bar(60, 120, Ce, Pe));
    }

    [Fact]
    public void ABarThatClosedBeforeThePause_IsNotAffected()
    {
        var f = new Feed().To(60);
        f.Future = f.Call = f.Put = false;
        f.To(100);
        Assert.Null(f.Bar(0, 60, Ce, Pe));
        Assert.NotNull(f.Bar(30, 60.001, Ce));
    }

    [Fact]
    public void AGapSeenOnlyAfterTheDataResumed_StillBlocksOnce_AndMarksItsBars()
    {
        var clock = new ManualClock(T0);
        var gate = new FeedIntegrityGate(new ExecutionServiceOptions(), clock);
        gate.Reset(T0);
        gate.Observe([new TickReceipt("FUT", T0, true), new TickReceipt(Ce, T0, false)], []);
        gate.Acknowledge();
        // the service did not run for 40 s; both ends of the gap arrive in one read, out of order
        clock.Now = S(41);
        gate.Observe([new TickReceipt("FUT", S(41), true), new TickReceipt(Ce, S(41), false), new TickReceipt("FUT", S(1), true), new TickReceipt(Ce, S(1), false)], []);
        Assert.NotNull(gate.Health().Interruption);
        Assert.Contains("futures data gap", gate.ContaminationOf(S(1), S(41), []));
        gate.Acknowledge();
        Assert.Equal(FeedHealth.Healthy, gate.Health());
    }

    [Fact]
    public void ARecordedDisconnection_BlocksAtOnce_WithoutWaitingForSilence_AndProtectsWhenItLasts()
    {
        var f = new Feed().To(30);
        var down = new FeedDisconnect(1, S(30), null);
        f.Gate.Observe([], [down]);
        Assert.Contains("broker connection is down", f.Interruption);
        Assert.Null(f.Protective);
        Assert.Contains("broker disconnection", f.Bar(0, 31));
        f.Clock.Now = S(60);                                           // no tick, no bar, no further read
        Assert.NotNull(f.Protective);
        f.Gate.Observe([new TickReceipt("FUT", S(60), true), new TickReceipt(Ce, S(60), false)], [down with { EndedAt = S(60) }]);
        f.Gate.Acknowledge();
        Assert.Equal(FeedHealth.Healthy, f.Gate.Health());
        Assert.Contains("broker disconnection", f.Bar(55, 65));
        Assert.Null(f.Bar(63, 90));
    }

    [Fact]
    public void AShortReconnect_SeenOnlyWhenOver_IsStillAnnounced_AndMarksItsBar()
    {
        var f = new Feed().To(30);
        f.Gate.Observe([], [new FeedDisconnect(7, S(28), S(29.5))]);
        Assert.NotNull(f.Interruption);
        Assert.NotNull(f.Bar(0, 30));
        f.Gate.Acknowledge();
        Assert.Null(f.Interruption);
    }

    [Fact]
    public void RepeatedInterruptions_AreEachAnnounced()
    {
        var f = new Feed().To(30);
        for (var i = 0; i < 2; i++)
        {
            var start = 30 + i * 100;
            f.To(start);
            f.Future = false;
            f.To(start + 15);
            Assert.NotNull(f.Interruption);
            f.Future = true;
            f.To(start + 40);
            Assert.Null(f.Interruption);
            Assert.NotNull(f.Bar(start, start + 20));
        }

        Assert.Null(f.Bar(60, 125));
    }

    [Fact]
    public void LiveSilence_FollowsTheMonotonicClock_NotTheWallClock()
    {
        var f = new Feed().To(30);
        f.Clock.Monotonic = S(30);
        f.Clock.Now = S(600);                                          // a wall-clock step forward: no time has really passed
        Assert.Null(f.Interruption);
        f.Clock.Now = S(31);
        f.Clock.Monotonic = S(45);                                     // 15 s really passed while the wall clock barely moved
        Assert.Contains("no futures or option data", f.Interruption);
    }

    [Fact]
    public void TheLimit_IsConfigurable()
    {
        var f = new Feed(new ExecutionServiceOptions { FuturesSilence = TimeSpan.FromSeconds(20) }).To(30);
        f.Future = false;
        f.To(49);
        Assert.Null(f.Interruption);
        f.To(50);
        Assert.NotNull(f.Interruption);
    }

    [Fact]
    public void UnknownIsNeverHealthy()
    {
        var clock = new ManualClock(T0);
        var gate = new FeedIntegrityGate(new ExecutionServiceOptions(), clock);
        Assert.Contains("unknown", gate.Health().Interruption);
        Assert.Contains("unknown", gate.ContaminationOf(S(0), S(60), []));

        var f = new Feed().To(30);
        f.Gate.Unknown("the stored feed data cannot be read");
        Assert.False(f.Gate.IsKnown);
        Assert.Contains("unknown", f.Interruption);
        Assert.Contains("unknown", f.Bar(0, 30));
        f.Gate.Known();
        Assert.Null(f.Interruption);
    }

    [Fact]
    public void HistoryWithoutAnyTick_IsAGapFromTheStartOfTheHistory()
    {
        var clock = new ManualClock(S(120));
        var gate = new FeedIntegrityGate(new ExecutionServiceOptions(), clock);
        gate.Reset(S(0));
        gate.Observe([new TickReceipt("FUT", S(120), true), new TickReceipt(Ce, S(120), false)], []);
        Assert.NotNull(gate.ContaminationOf(S(0), S(60), []));
    }

    [Fact]
    public void OutsideMarketHours_NothingIsAnInterruption_AndThePreOpenPauseIsNotCounted()
    {
        var open = new DateTimeOffset(2026, 10, 7, 3, 45, 0, TimeSpan.Zero);       // 09:15 IST
        var clock = new ManualClock(open.AddMinutes(-30));
        var gate = new FeedIntegrityGate(new ExecutionServiceOptions(), clock);
        gate.Reset(open.AddMinutes(-30));
        Assert.Equal(FeedHealth.Healthy, gate.Health());
        clock.Now = open.AddSeconds(5);
        Assert.Equal(FeedHealth.Healthy, gate.Health());
        gate.Observe([new TickReceipt("FUT", open.AddSeconds(5), true), new TickReceipt(Ce, open.AddSeconds(5), false)], []);
        Assert.Equal(FeedHealth.Healthy, gate.Health());
        clock.Now = open.AddHours(7);
        Assert.Equal(FeedHealth.Healthy, gate.Health());
    }

    [Theory]
    [InlineData("FuturesSilenceSeconds", 0)] [InlineData("OptionSilenceSeconds", 301)] [InlineData("BasketContractSilenceSeconds", 400)]
    [InlineData("CatchUpSettleSeconds", 61)] [InlineData("InterruptionProtectiveSeconds", 5)]
    public void TheSettings_AreValidated(string key, int value)
    {
        var d = new ExecutionServiceOptions();
        var v = TimeSpan.FromSeconds(value);
        var options = key switch
        {
            "FuturesSilenceSeconds" => d with { FuturesSilence = v },
            "OptionSilenceSeconds" => d with { OptionSilence = v },
            "BasketContractSilenceSeconds" => d with { BasketContractSilence = v },
            "CatchUpSettleSeconds" => d with { CatchUpSettle = v },
            _ => d with { InterruptionProtectiveAfter = v },
        };
        Assert.DoesNotContain(d.Validate(), e => e.Contains(key));
        Assert.Contains(options.Validate(), e => e.Contains(key));
    }

    [Fact]
    public void ThePolicy_BlocksEveryEntry_AndRequestsExitsOnlyForHeldPositions()
    {
        var now = S(600);
        ProtectionContext Context(bool held, string? interruption, string? protective) => new(
            now, new TimeOnly(9, 40), new ObserverState(true, NiftySignal.AdaptiveObserverData.AdaptiveRuntimeStatus.Live, now, false, now, 10), held, TimeSpan.Zero, now, true, null,
            TicksReadFrom: now.AddSeconds(-600), ObserverReadAt: now,
            Interruption: interruption, ProtectiveInterruption: protective);
        SafetyState Of(ProtectionContext c) => ProtectionPolicy.Evaluate(c, new ExecutionServiceOptions());

        var brief = Of(Context(true, "feed interrupted: no futures data", null));
        Assert.Equal("feed interrupted: no futures data", brief.EntryBlock);
        Assert.Equal("feed interrupted: no futures data", brief.Invalidate);
        Assert.Null(brief.Flatten);

        var limit = SafetyState.InterruptionPrefix + " the protective limit of 30 s";
        Assert.Equal(limit, Of(Context(true, "feed interrupted: no futures data", limit)).Flatten);
        Assert.Null(Of(Context(false, "feed interrupted: no futures data", limit)).Flatten);
        Assert.Equal(SafetyState.Healthy, Of(Context(true, null, null)));
    }
}
