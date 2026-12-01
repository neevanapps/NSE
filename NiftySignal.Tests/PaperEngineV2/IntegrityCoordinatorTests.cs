using NiftySignal.ExecutionService;
using NiftySignal.PaperEngineV2.Execution;
using NiftySignal.Tests.Trading.Data;
using ExitReason = NiftySignal.PaperEngineV2.Execution.ExitReason;
using Rig = NiftySignal.Tests.PaperEngineV2.ExecutionServicePostgresTests.Rig;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>
/// The integrity gate through the coordinator on a real PostgreSQL ledger (skipped without <c>NSE_TRADING_TEST_DB</c>) with a scripted feed: blocking, bar ordering, protection without another tick or bar,
/// and a restart that keeps knowledge of affected bars.
/// </summary>
[Collection("PostgresTradingTests")]
public class IntegrityCoordinatorTests
{
    static StrategyRuntime Runtime(ExecutionCoordinator c) => c.Engine!.Runtimes.Single();

    [PostgresFact]
    public async Task FuturesSilence_BlocksEntries_WhileOptionsKeepUpdating_AndExitsAtTheLimit()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, alerts) = rig.New();
        await rig.HoldAsync(c);
        var cut = rig.Clock.Now;
        rig.Feed.Heard = r => !r.IsFuture || r.ReceivedAt <= cut;
        rig.Advance(12);
        await rig.CycleAsync(c);
        Assert.Contains("no futures data", c.Snapshot!.EntryBlock);
        Assert.Contains(alerts.Active, a => a.Contains("market data integrity"));
        Assert.Empty(c.Engine!.Events.OfType<ExitRequested>());

        rig.Advance(20);
        await rig.CycleAsync(c);
        var requested = Assert.Single(c.Engine.Events.OfType<ExitRequested>());
        Assert.Equal(ExitReason.Protective, requested.Reason);
        Assert.StartsWith(SafetyState.InterruptionPrefix, requested.Detail);
    }

    [PostgresFact]
    public async Task AFullInterruption_RequestsTheExitWithoutAnyTickOrBar_AndFillsOnlyOnALaterQuote()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, _) = rig.New();
        await rig.HoldAsync(c);
        var cut = rig.Clock.Now;
        rig.Feed.Heard = r => r.ReceivedAt <= cut;
        for (var i = 0; i < 40; i++) { rig.Advance(1); await rig.CycleAsync(c, quotes: false); }
        Assert.Single(c.Engine!.Events.OfType<ExitRequested>());
        Assert.Empty(c.Engine.Events.OfType<ExitFilled>());
        Assert.Contains(c.Snapshot!.Conditions, x => x.Contains("held contract"));

        rig.Feed.Heard = _ => true;
        rig.Advance(1);
        await rig.CycleAsync(c);
        rig.Advance(1);
        await rig.CycleAsync(c);
        Assert.Single(c.Engine.Events.OfType<ExitFilled>());
    }

    [PostgresFact]
    public async Task ABarNewerThanTheTicksRead_WaitsForTheNextCycle()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, _) = rig.New();
        await rig.BarAsync(c, 1);
        rig.Feed.ThroughTickId = 0;
        await rig.BarAsync(c, 2);
        Assert.Equal(1, c.Snapshot!.LastBarSeq ?? 1);
        Assert.Equal(1L, await rig.CountAsync("pev2_execution_journal"));
        rig.Feed.ThroughTickId = long.MaxValue;
        rig.Advance(1);
        await rig.CycleAsync(c);
        Assert.Equal(2L, await rig.CountAsync("pev2_execution_journal"));
    }

    [PostgresFact]
    public async Task UnreadableIntegrity_IsNotHealthy()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, _) = rig.New();
        rig.Feed.IntegrityFails = true;
        for (var seq = 1; seq <= 5; seq++) await rig.BarAsync(c, seq, dir: seq == 5 ? 10 : 0);
        Assert.Contains("unknown", c.Snapshot!.EntryBlock);
        Assert.Empty(c.Engine!.Events.OfType<EntryOrderPlaced>());
        Assert.True(Runtime(c).Recovery.CleanBarsRequired > 0);
    }

    [PostgresFact]
    public async Task ARestart_KeepsTheContaminatedWindow()
    {
        await using var rig = await Rig.CreateAsync();
        var (first, _) = rig.New();
        await rig.BarAsync(first, 1);
        var cut = rig.Clock.Now.AddSeconds(5);
        var back = cut.AddSeconds(30);
        rig.Feed.Heard = r => r.ReceivedAt <= cut || r.ReceivedAt >= back;
        await rig.BarAsync(first, 2);
        await rig.BarAsync(first, 3);
        var recovery = Runtime(first).Recovery;
        Assert.Equal(2, recovery.Bar);
        await first.DisposeAsync();

        var (second, _) = rig.New();
        rig.Advance(2);
        await rig.CycleAsync(second);
        Assert.True(second.Snapshot!.Reconciled, string.Join("; ", second.Snapshot.Conditions));
        Assert.Equal(recovery, Runtime(second).Recovery);
        await rig.BarAsync(second, 4, dir: 10);
        Assert.Empty(second.Engine!.Events.OfType<EntryOrderPlaced>());
    }

    [PostgresFact]
    public async Task AGapWhileExecutionWasDown_IsFoundFromTheStoredData()
    {
        await using var rig = await Rig.CreateAsync();
        var (first, _) = rig.New();
        await rig.BarAsync(first, 1);
        await rig.BarAsync(first, 2);
        await first.DisposeAsync();
        var cut = rig.Clock.Now.AddSeconds(10);
        var back = cut.AddSeconds(40);
        rig.Feed.Heard = r => r.ReceivedAt <= cut || r.ReceivedAt >= back;

        var (second, _) = rig.New();
        rig.Feed.Bars[3] = ExecFixtures.Fr(3);
        await rig.BarAsync(second, 4, dir: 10);
        Assert.Equal(3, Runtime(second).Recovery.Bar);
        Assert.Empty(second.Engine!.Events.OfType<EntryOrderPlaced>());
    }
}
