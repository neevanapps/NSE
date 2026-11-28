using Microsoft.Extensions.Logging;
using NiftySignal.ExecutionService;
using NiftySignal.PaperEngineV2.Core.Frames;
using NiftySignal.PaperEngineV2.Execution;
using NiftySignal.PaperEngineV2.Core.Pipeline;

namespace NiftySignal.Tests.PaperEngineV2;

sealed class LineLog : ILogger
{
    public List<(LogLevel Level, string Text, Exception? Error)> Lines { get; } = [];
    public bool Throw { get; set; }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var text = formatter(state, exception);
        if (Throw && text.StartsWith("TradeDecision", StringComparison.Ordinal)) throw new IOException("log sink down");
        Lines.Add((logLevel, text, exception));
    }

    public List<string> Starting(string prefix) => Lines.Where(l => l.Text.StartsWith(prefix, StringComparison.Ordinal)).Select(l => l.Text).ToList();
}

/// <summary>The trade-decision log and the rate-limited failure log: what is written, and that a logging or opportunity-store failure never reaches the simulation.</summary>
public class ExecutionLoggingTests
{
    static (PaperEngine Engine, LineLog Log, ManualClock Clock) Run(LineLog log, IEnumerable<(MarketStateFrame Frame, FrameDisposition? Disposition)> frames, string[]? ids = null)
    {
        var strategies = (ids ?? ["S01"]).Select(i => ExecFixtures.Strat(i)).ToList();
        var sink = new ListOpportunitySink();
        var engine = new PaperEngine(strategies, ExecFixtures.Options(), null, sink);
        var clock = new ManualClock(FrameFixtures.End(0));
        var decisions = new DecisionLog(log, clock, strategies);
        MarketStateFrame? previous = null;
        foreach (var (frame, disposition) in frames)
        {
            var from = sink.Rows.Count;
            var input = ExecutionInput.FromFrame(frame, previous, disposition ?? ExecFixtures.Allowed);
            ExecFixtures.Process(engine, frame, input.Disposition!);
            decisions.Committed(engine, input, sink.Rows.Skip(from).ToList(), new DecisionLog.Progress(input.Now, null, frame.Identity.BarSeq));
            previous = frame;
        }

        return (engine, log, clock);
    }

    [Fact]
    public void EveryCompletedBar_HasExactlyOneLinePerStrategy_WithTheDecisionValues()
    {
        var (_, log, _) = Run(new LineLog(),
            [(ExecFixtures.Fr(5, dir: 0), null), (ExecFixtures.Fr(6, dir: 10), null), (ExecFixtures.Fr(7, dir: 0, quotes: [new("CE26000", 125.5, 127)]), null), (ExecFixtures.Fr(8, dir: 0, verified: false), null)],
            ["S01", "S02"]);
        foreach (var id in new[] { "S01", "S02" })
        {
            foreach (var bar in new[] { 5, 6, 7 })
                Assert.Single(log.Starting("TradeDecision "), l => l.Contains($"bar={bar} strategy={id} "));
            Assert.Single(log.Starting("TradeNotEvaluated "), l => l.Contains($"bar=8 strategy={id} ") && l.Contains("unverified frame"));
        }

        var signal = log.Starting("TradeDecision ").First(l => l.Contains("bar=6 strategy=S01 "));
        Assert.Contains("direction=CE", signal);
        Assert.Contains("result=Placed", signal);
        Assert.Contains("[CE26000] bid 125 ask 126 mid 125.5 spread 1 age 300ms", signal);
        Assert.Contains("opt.atm.strict.dir:pct", signal);
        var quiet = log.Starting("TradeDecision ").First(l => l.Contains("bar=5 strategy=S01 "));
        Assert.Contains("direction=Neutral", quiet);
        Assert.Contains("candidates=no signal side", quiet);
        Assert.Contains(log.Starting("TradeOutcome "), l => l.Contains("decisionBar=6 resolvedBar=7 strategy=S01 ") && l.Contains("result=Filled"));
    }

    [Fact]
    public void AFailingLogSink_DoesNotReachTheSimulation()
    {
        var (engine, log, _) = Run(new LineLog { Throw = true }, [(ExecFixtures.Fr(5, dir: 10), null), (ExecFixtures.Fr(6, dir: 0, quotes: [new("CE26000", 125.5, 127)]), null)]);
        Assert.Single(engine.Events.OfType<EntryOrderPlaced>());
        Assert.Single(engine.Events.OfType<EntryFilled>());
        Assert.Contains(log.Lines, l => l.Text.StartsWith("Trade decision logging failed", StringComparison.Ordinal) && l.Error is IOException);
    }

    [Fact]
    public void AnOpportunityStoreFailure_IsLoggedOncePerEpisodeStep_AndNeverThrows()
    {
        var log = new LineLog();
        var clock = new ManualClock(FrameFixtures.End(0));
        var held = new ExecutionCoordinator.CommittedOpportunities(new ThrowingOpportunitySink(), new FailureEpisode(log, clock, "Opportunity log insert", "kept")) { HoldUntilCommit = true };
        var engine = new PaperEngine([ExecFixtures.Strat()], ExecFixtures.Options(), null, held);
        ExecFixtures.Run(engine, Enumerable.Range(1, 10).Select(i => ExecFixtures.Fr(i, dir: 0)));
        Assert.Empty(log.Lines);                                                     // nothing is written before the commit

        var rows = held.Flush();

        Assert.Equal(10, rows.Count);
        Assert.Equal(3, log.Lines.Count);                                            // first three, then every 60th
        Assert.All(log.Lines, l => Assert.IsType<InvalidOperationException>(l.Error));
        Assert.Empty(held.Flush());
    }

    [Fact]
    public void ARepeatingFailure_IsSummarised_AndRecoveryReportsCountAndDuration()
    {
        var log = new LineLog();
        var clock = new ManualClock(FrameFixtures.End(0));
        var episode = new FailureEpisode(log, clock, "Read", "Retried.", every: 10);
        for (var i = 0; i < 25; i++) { episode.Failed(new TimeoutException("t"), "ctx"); clock.Now = clock.Now.AddSeconds(1); }
        Assert.Equal(5, log.Lines.Count);                                            // 1, 2, 3, 10, 20
        episode.Succeeded();
        episode.Succeeded();
        Assert.Equal(6, log.Lines.Count);
        Assert.Contains("recovered after 25 failure(s) over 25s", log.Lines[^1].Text);
    }
}
