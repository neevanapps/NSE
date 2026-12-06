using NiftySignal.PaperEngineV2.Execution;
using NiftySignal.Tests.Trading.Data;
using Rig = NiftySignal.Tests.PaperEngineV2.ExecutionServicePostgresTests.Rig;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>
/// Item 7.1 fault injection on a real PostgreSQL ledger: a protective flatten while the executable quote is missing or delayed, a restart while the protection is still outstanding, and the eventual closure. The
/// ProtectionEpisode diagnostics must give one start line (never one per cycle), one line per position that leaves the open set with the seconds since the request, and one end line, in every case, so that a
/// dashboard "ProtectionOutstanding" interval can be proven transient from the log. Whether the historical 2026-12-04 incidents were this mechanism is NOT established by these tests.
/// </summary>
[Collection("PostgresTradingTests")]
public class ProtectionFaultInjectionTests
{
    [PostgresFact]
    public async Task MissingThenDelayedQuote_KeepsTheExitOutstanding_ThenClosesIt_WithOneStartOnePositionCloseAndOneEnd()
    {
        await using var rig = await Rig.CreateAsync();
        var log = new LineLog();
        var (c, alerts) = rig.New(log: log);
        await rig.HoldAsync(c);
        var held = Assert.Single(c.Engine!.Events.OfType<EntryFilled>());

        // the Observer heartbeat goes stale: the protective flatten is requested, and for several minutes no executable quote arrives (missing, then delayed)
        for (var i = 0; i < 6; i++) { rig.Advance(40); await rig.CycleAsync(c, quotes: false, beat: false); }
        Assert.Single(c.Engine.Events.OfType<ExitRequested>(), e => e.Reason == ExitReason.Protective);
        Assert.Empty(c.Engine.Events.OfType<ExitFilled>());
        Assert.NotNull(c.Snapshot!.Flatten);
        Assert.Equal("Protecting", c.Snapshot.Status);
        Assert.Contains(alerts.Active, a => a.Contains("NOT filled"));
        var started = log.Starting("ProtectionEpisode started");
        Assert.Single(started);                                                           // once per episode, never per cycle
        Assert.Contains("observer heartbeat is stale", started[0]);
        Assert.Contains(held.PositionId, started[0]);                                     // correlates the episode to the position id of the ledger

        // the delayed quote finally arrives: the exit fills once, at that quote
        rig.Advance(5); await rig.CycleAsync(c, beat: false);
        var fill = Assert.Single(c.Engine.Events.OfType<ExitFilled>());
        Assert.Equal(held.PositionId, fill.PositionId);
        var closed = Assert.Single(log.Starting("ProtectionEpisode position"));
        Assert.Contains(held.PositionId, closed);

        // the Observer comes back: the episode ends and says nothing is left open
        rig.Advance(1); await rig.CycleAsync(c);
        var ended = Assert.Single(log.Starting("ProtectionEpisode ended"));
        Assert.Contains("positions still open: 0", ended);
        Assert.Single(log.Starting("ProtectionEpisode started"));
        Assert.Equal(1L, await rig.CountAsync("pev2_events", "kind = 'ExitFilled'"));
    }

    [PostgresFact]
    public async Task ARestartWhileProtectionIsOutstanding_KeepsTheSingleExitRequest_RestartsTheEpisodeLog_AndFillsOnce()
    {
        await using var rig = await Rig.CreateAsync();
        var log1 = new LineLog();
        var (c, _) = rig.New(log: log1);
        await rig.HoldAsync(c);
        for (var i = 0; i < 3; i++) { rig.Advance(40); await rig.CycleAsync(c, quotes: false, beat: false); }
        var request = Assert.Single(c.Engine!.Events.OfType<ExitRequested>());
        Assert.Empty(c.Engine.Events.OfType<ExitFilled>());
        Assert.Single(log1.Starting("ProtectionEpisode started"));

        await c.DisposeAsync();                                                           // the process dies with the exit outstanding
        var log2 = new LineLog();
        (c, _) = rig.New(log: log2);
        rig.Advance(2); await rig.CycleAsync(c, quotes: false, beat: false);
        Assert.True(c.Snapshot!.Reconciled, string.Join("; ", c.Snapshot.Conditions));
        Assert.Equal(request.EventId, Assert.Single(c.Engine!.Events.OfType<ExitRequested>()).EventId);      // recovered from the journal, not requested a second time
        Assert.Empty(c.Engine.Events.OfType<ExitFilled>());
        Assert.NotNull(c.Snapshot.Flatten);
        Assert.Single(log2.Starting("ProtectionEpisode started"));                         // the restarted process opens its own episode line, naming the same position
        Assert.Contains(request.PositionId, log2.Starting("ProtectionEpisode started")[0]);

        rig.Advance(2); await rig.CycleAsync(c, beat: false);                              // a quote arrives after the restart
        Assert.Single(c.Engine.Events.OfType<ExitFilled>());
        Assert.Equal(1L, await rig.CountAsync("pev2_events", "kind = 'ExitFilled'"));
        Assert.Equal(1L, await rig.CountAsync("pev2_events", "kind = 'ExitRequested'"));
        Assert.Single(log2.Starting("ProtectionEpisode position"));
    }
}
