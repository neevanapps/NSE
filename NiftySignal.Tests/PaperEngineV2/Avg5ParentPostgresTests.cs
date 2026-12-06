using System.Text.Json;
using System.Text.Json.Nodes;
using NiftySignal.ExecutionService;
using NiftySignal.PaperEngineV2.Core.Config;
using NiftySignal.PaperEngineV2.Core.Evaluation;
using NiftySignal.PaperEngineV2.Data;
using NiftySignal.PaperEngineV2.Execution;
using NiftySignal.Tests.Trading.Data;
using Rig = NiftySignal.Tests.PaperEngineV2.ExecutionServicePostgresTests.Rig;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>
/// Item 2 on a REAL PostgreSQL ledger: the parent-bound AVG5 lifecycle through the real coordinator, the durable journal and process restarts (the engine is rebuilt by replaying the journal each time and must reproduce
/// the stored ledger). Parent S01 (reverses on a confirmed opposite signal) and S02 = its AVG5 variant.
/// </summary>
[Collection("PostgresTradingTests")]
public class Avg5ParentPostgresTests
{
    static CompiledStrategy[] Strategies() =>
    [
        ExecFixtures.Strat("S01", o => o["exit"]!["onOppositeEntrySignal"] = "ExitThenEnterOpposite"),
        ExecFixtures.Strat("S02", o => { o["exit"]!["onOppositeEntrySignal"] = "ExitThenEnterOpposite"; o["entryTiming"] = "Avg5Pullback"; o["avg5Parent"] = "S01"; }),
    ];

    static string State(ExecutionCoordinator c) => JsonSerializer.Serialize(new
    {
        Strategies = c.Engine!.Statuses(),
        Positions = c.Engine.Runtimes.SelectMany(r => r.Positions()),
        Events = c.Engine.Events.Select(EventSerializer.Serialize),
    });

    [PostgresFact]
    public async Task ParentBoundAvg5_SurvivesRestarts_OneEntryPerParent_ExitsWithTheParent_AndReportsThePairs()
    {
        await using var rig = await Rig.CreateAsync();
        var strategies = Strategies();
        double average = 100;                                                // below every mid: the AVG5 condition is NOT met
        rig.Feed.Average = _ => average;
        var (c, _) = rig.New(strategies: strategies);

        async Task Restart(bool refeed = false)
        {
            var before = State(c);
            var journaled = await rig.CountAsync("pev2_execution_journal");
            var stored = await rig.CountAsync("pev2_events");
            await c.DisposeAsync();
            (c, _) = rig.New(strategies: strategies);
            // with a pending reversal and an outstanding exit a restarted process re-reads the recent ticks of the feed (its startup lookback): the same instant's quotes, never newer than the last cycle; without them the pending intent is cancelled as stale
            if (refeed) { rig.Feed.Quote("CE26000", 125.5, 127, rig.Clock.Now.AddMilliseconds(-100)); rig.Feed.Quote("PE26000", 125, 126, rig.Clock.Now.AddMilliseconds(-100)); rig.Feed.Quote("CE25950", 129, 130, rig.Clock.Now.AddMilliseconds(-100)); }
            await rig.CycleAsync(c, quotes: false);
            Assert.True(c.Snapshot!.Reconciled, string.Join("; ", c.Snapshot.Conditions));
            Assert.Equal(before, State(c));
            Assert.InRange(await rig.CountAsync("pev2_execution_journal"), journaled, journaled + 1);
            Assert.Equal(stored, await rig.CountAsync("pev2_events"));       // nothing booked twice by the replay
        }

        for (var seq = 1; seq <= 4; seq++) await rig.BarAsync(c, seq);
        await rig.BarAsync(c, 5, dir: 10);
        rig.Advance(2); await rig.CycleAsync(c);
        var parent = Assert.Single(c.Engine!.Events.OfType<EntryFilled>(), f => f.StrategyId == "S01");
        Assert.Empty(c.Engine.Events.OfType<EntryOrderPlaced>().Where(o => o.StrategyId == "S02"));      // the original is active, the AVG5 condition is not met: waiting

        await Restart();                                                     // restart with the AVG5 eligibility pending

        // ten minutes (ten more bars with no signal): far beyond the former 60-second validity, nothing cancelled, nothing placed
        for (var seq = 6; seq <= 15; seq++) await rig.BarAsync(c, seq);
        Assert.Empty(c.Engine.Events.OfType<EntryIntentCancelled>().Where(e => e.StrategyId == "S02"));
        Assert.Empty(c.Engine.Events.OfType<EntryOrderPlaced>().Where(o => o.StrategyId == "S02"));

        await Restart();                                                     // a second restart, still pending

        // the original's contract rises out of the premium range; another contract stays inside 100-150: the AVG5 entry selects it NOW, and the Avg5 test uses that same contract
        average = 200;                                                       // the average is read once per completed bar; the restarted consumer also needs 3 contiguous frames before it trusts the feed again
        async Task Publish(int seq)
        {
            rig.Clock.Now = FrameFixtures.End(seq).AddSeconds(1);
            rig.Feed.Bars[seq] = ExecFixtures.Fr(seq, 0);
            rig.Feed.Quote("CE26000", 160, 161, rig.Clock.Now.AddMilliseconds(-100));
            rig.Feed.Quote("CE25950", 129, 130, rig.Clock.Now.AddMilliseconds(-100));
            rig.Feed.Quote("PE26000", 125, 126, rig.Clock.Now.AddMilliseconds(-100));
            await rig.CycleAsync(c, quotes: false);
        }
        async Task Tick(double seconds) { rig.Advance(seconds); rig.Feed.Quote("CE25950", 129, 130, rig.Clock.Now.AddMilliseconds(-100)); await rig.CycleAsync(c); }       // the paired contract keeps quoting
        await Publish(16); await Publish(17); await Publish(18);
        Assert.Single(c.Engine.Events.OfType<EntryOrderPlaced>(), o => o.StrategyId == "S02");
        rig.Advance(1); rig.Feed.Quote("CE25950", 129, 130, rig.Clock.Now.AddMilliseconds(-100));                   // a later quote fills it
        await rig.CycleAsync(c, quotes: false);
        var pair = Assert.Single(c.Engine.Events.OfType<Avg5ParentPaired>());
        var childFill = Assert.Single(c.Engine.Events.OfType<EntryFilled>(), f => f.StrategyId == "S02");
        Assert.Equal(parent.PositionId, pair.ParentTradeId);
        Assert.Equal("CE26000", pair.ParentToken);
        Assert.Equal("CE25950", pair.ExecutionToken);                         // a different contract from the original
        Assert.Equal(childFill.Token, pair.ExecutionToken);                   // the evidence and the fill are the same contract
        Assert.InRange((double)childFill.FillPrice, 100, 150);                // the existing premium range is respected
        Assert.True(pair.EntryDelaySeconds > 60, "entered after the former timeout");

        await Restart();                                                     // restart with the pair open

        // the same signal and many cycles after the restart: still one AVG5 entry for the one original
        rig.Feed.Quote("CE26000", 125.5, 127, rig.Clock.Now.AddMilliseconds(-100));
        await rig.BarAsync(c, 19, dir: 10); await rig.BarAsync(c, 20); await rig.BarAsync(c, 21);      // (the restarted consumer needs 3 contiguous frames before entries are trusted again)
        for (var i = 0; i < 10; i++) await Tick(4);
        Assert.Single(c.Engine.Events.OfType<EntryFilled>(), f => f.StrategyId == "S02" && f.Right == OptionRight.Call);
        Assert.Single(c.Engine.Events.OfType<Avg5ParentPaired>());

        // a confirmed reversal: the original exits and the paired position exits with it (same input), then the restart happens BEFORE any exit fill
        await rig.BarAsync(c, 22, dir: -10);
        var childExit = Assert.Single(c.Engine.Events.OfType<ExitRequested>(), e => e.StrategyId == "S02" && e.PositionId == pair.PositionId);
        Assert.Equal(ExitReason.ParentClosed, childExit.Reason);
        Assert.Empty(c.Engine.Events.OfType<ExitFilled>().Where(f => f.StrategyId == "S02"));
        await Restart(refeed: true);
        for (var i = 0; i < 6; i++) await Tick(2);
        Assert.Single(c.Engine.Events.OfType<ExitFilled>(), f => f.StrategyId == "S02" && f.PositionId == pair.PositionId);
        Assert.DoesNotContain(c.Engine.Runtimes.Single(r => r.StrategyId == "S02").Positions(), p => p.Right == OptionRight.Call && p.State == PositionState.Open);

        // the reversed (put) original gets its OWN eligibility and exactly one pair
        await rig.BarAsync(c, 23); await rig.BarAsync(c, 24); await rig.BarAsync(c, 25);   // the restarted consumer needs its contiguous frames before the put side may enter
        for (var i = 0; i < 8; i++) await Tick(2);
        var pairs = c.Engine.Events.OfType<Avg5ParentPaired>().ToList();
        Assert.Equal(2, pairs.Count);
        Assert.NotEqual(pairs[0].ParentTradeId, pairs[1].ParentTradeId);
        Assert.Equal(OptionRight.Put, pairs[1].ParentRight);
        Assert.Equal(1, c.Engine.Events.OfType<EntryFilled>().Count(f => f.StrategyId == "S02" && f.Right == OptionRight.Put));
        await Restart();

        // the durable ledger carries the pair evidence and the report built from it
        Assert.Equal(2, await rig.CountAsync("pev2_events", "kind = 'Avg5ParentPaired'"));
        var rows = await Avg5PairingReport.ReadAsync(new PostgresEventStore(rig.Db), DateTimeOffset.UtcNow.AddYears(-30), DateTimeOffset.UtcNow.AddYears(30), ["S01"], default);
        Assert.Equal(2, rows.Count(r => r.Status.StartsWith("Paired")));
        var first = rows.Single(r => r.OriginalTradeId == parent.PositionId);
        Assert.Equal("CE26000", first.OriginalContract);
        Assert.Equal("CE25950", first.Avg5Contract);
        Assert.Equal(pair.PositionId, first.Avg5TradeId);
        Assert.NotNull(first.Avg5ExitAt); Assert.NotNull(first.Avg5NetPnl); Assert.Equal("ParentClosed", first.Avg5ExitReason);
        var csv = Avg5PairingReport.ToCsv(rows);
        Assert.Contains("OriginalTradeId", csv.Split('\n')[0]);
        Assert.Contains("EntryDelaySeconds", csv.Split('\n')[0]);
    }

    [Fact]
    public void PairingReport_ListsAnOriginalWithoutAnAvg5Trade_AsUnmatched()
    {
        var at = new DateTimeOffset(2026, 12, 7, 4, 0, 0, TimeSpan.Zero);
        var rows = Avg5PairingReport.Build([new EntryFilled("e1", "S01", "h", 1, at, "i1", "P1", OptionRight.Call, "CE26000", 65, 126m, 20m, at, 1, 650)], ["S01"]);
        var row = Assert.Single(rows);
        Assert.Equal("UnmatchedOriginal", row.Status);
        Assert.Null(row.Avg5TradeId);
        Assert.Contains("UnmatchedOriginal", Avg5PairingReport.ToCsv(rows));
    }
}
