using NiftySignal.PaperEngineV2.Execution;
using NiftySignal.Tests.PaperEngineV2;
using NiftySignal.Tests.Trading.Data;
using Rig = NiftySignal.Tests.PaperEngineV2.ExecutionServicePostgresTests.Rig;

namespace NiftySignal.Tests.SessionShutdown;

/// <summary>The completion conditions of the paper execution service, on the real ledger schema.</summary>
[Collection("PostgresTradingTests")]
public class ExecutionShutdownTests
{
    static void AfterHours(Rig rig) => rig.Clock.Now = ShutdownRig.Ist(FrameFixtures.Day, 15, 25);

    /// <summary>The scheduled liquidation closes the held position on live quotes; then the clock is at the earliest shutdown time.</summary>
    static async Task LiquidateAsync(Rig rig, NiftySignal.ExecutionService.ExecutionCoordinator c)
    {
        rig.Clock.Now = ShutdownRig.Ist(FrameFixtures.Day, 15, 8, 1);
        for (var i = 0; i < 4; i++) { await rig.CycleAsync(c); rig.Advance(2); }
        Assert.Single(c.Engine!.Events.OfType<ExitFilled>());
        AfterHours(rig);
        await rig.CycleAsync(c);
    }

    [PostgresFact]
    public async Task AFlatReconciledSession_HasNoBlocker_AndTheCheckWritesNothing()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, _) = rig.New();
        await rig.HoldAsync(c);
        await LiquidateAsync(rig, c);
        var events = await rig.CountAsync("pev2_events");
        Assert.Empty(await c.SessionCompletionBlockersAsync(default));
        Assert.Empty(await c.SessionCompletionBlockersAsync(default));
        Assert.Equal(events, await rig.CountAsync("pev2_events"));
    }

    [PostgresFact]
    public async Task AnOpenPosition_Blocks_AndNothingIsClosedForIt()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, _) = rig.New();
        await rig.HoldAsync(c);
        AfterHours(rig);
        await rig.CycleAsync(c, quotes: false);                   // nothing to fill against
        var blockers = await c.SessionCompletionBlockersAsync(default);
        Assert.Contains(blockers, b => b.Contains("not exited"));
        Assert.Empty(c.Engine!.Events.OfType<ExitFilled>());
    }

    [PostgresFact]
    public async Task APendingEntryOrder_Blocks_AndSoDoesAnOpenEntryWindow()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, _) = rig.New();
        for (var seq = 1; seq <= 4; seq++) await rig.BarAsync(c, seq);
        await rig.BarAsync(c, 5, dir: 10);
        var blockers = await c.SessionCompletionBlockersAsync(default);
        Assert.Contains(blockers, b => b.Contains("pending entry"));
        Assert.Contains(blockers, b => b.Contains("window is not over"));
    }

    [PostgresFact]
    public async Task ALedgerThatNoLongerMatches_Blocks()
    {
        await using var rig = await Rig.CreateAsync();
        var (c, _) = rig.New();
        await rig.HoldAsync(c);
        await LiquidateAsync(rig, c);
        Assert.Empty(await c.SessionCompletionBlockersAsync(default));
        await using (var delete = rig.Db.CreateCommand("ALTER TABLE pev2.pev2_events DISABLE TRIGGER USER; DELETE FROM pev2.pev2_events"))
            await delete.ExecuteNonQueryAsync();
        Assert.Contains(await c.SessionCompletionBlockersAsync(default), b => b.Contains("differs from the engine"));
    }

    [PostgresFact]
    public async Task AFailedLedgerCommit_Blocks_UntilTheStateIsRebuilt()
    {
        await using var rig = await Rig.CreateAsync();
        var fail = false;
        var (c, _) = rig.New(beforeCommit: _ => fail ? throw new TimeoutException() : Task.CompletedTask);
        await rig.BarAsync(c, 1);
        fail = true;
        await Assert.ThrowsAsync<TimeoutException>(() => rig.BarAsync(c, 2));
        AfterHours(rig);
        Assert.Contains(await c.SessionCompletionBlockersAsync(default), b => b.Contains("not rebuilt"));
        fail = false;
        await rig.CycleAsync(c);
        Assert.Empty(await c.SessionCompletionBlockersAsync(default));
    }
}
