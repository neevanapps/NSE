using System.Text.Json;
using NiftySignal.Tests.Trading.Adapters;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Research;
using Xunit.Abstractions;

namespace NiftySignal.Tests.Trading.Research;

/// <summary>
/// The exploratory N=2 persistence experiment (docs/research/PERSISTENCE_N2_PREREGISTRATION.md) on the SYNTHETIC session: the confirmation changes
/// entry eligibility only, never touches the baseline book, and a confirmed entry cannot be decided on the crossing bar. No market meaning.
/// </summary>
public class PersistenceTests(ITestOutputHelper output)
{
    private static readonly IReadOnlyList<SourceTick> Rows = SyntheticSession.Rows(new SyntheticSession.Options
    {
        Windows = new[] { (SyntheticSession.Ist(9, 15), SyntheticSession.Ist(13, 15)) },
    });

    private static readonly SessionFreeze Freeze = SyntheticSession.Freeze(Rows);

    private const string Base = "futstrict.prev15.cont";
    private const string P2 = "futstrict.prev15.cont.p2";

    private static readonly Lazy<SessionRun> Pair = new(() => SessionRunner.Run(Freeze, SyntheticSession.Translator(Freeze), Rows, ResearchMatrix.PersistencePair(), "synthetic-pair"));

    [Fact]
    public void ThePair_IsTheBaselineAndN2_AndTheFrozenMatrixIsUnchanged()
    {
        Assert.Equal(new[] { Base, P2 }, ResearchMatrix.PersistencePair().Select(v => v.Id));
        Assert.Equal(32, ResearchMatrix.Frozen().Count);
        Assert.All(ResearchMatrix.Frozen(), v => Assert.Equal(1, v.Persistence));
        Assert.DoesNotContain(ResearchMatrix.Frozen(), v => v.Id.EndsWith(".p2", StringComparison.Ordinal));
        Assert.Equal(ResearchMatrix.Frozen().Count, ResearchMatrix.Frozen().Select(v => v.Id).Distinct().Count());
    }

    [Fact]
    public void TheBaselineBookInThePair_IsIdenticalToTheSameVariantInTheFrozenMatrix()
    {
        var frozen = SessionRunner.Run(Freeze, SyntheticSession.Translator(Freeze), Rows, ResearchMatrix.Frozen(), "synthetic-frozen");
        var inFrozen = frozen.Result.Variants.Single(v => v.VariantId == Base);
        var inPair = Pair.Value.Result.Variants.Single(v => v.VariantId == Base);

        Assert.Equal(JsonSerializer.Serialize(inFrozen), JsonSerializer.Serialize(inPair));
    }

    [Fact]
    public void EveryN2Entry_IsDecidedOnAConfirmingBar_AfterTheCrossingBar_AndTheExitDriverIsUnchanged()
    {
        var run = Pair.Value.Result;
        var baseline = run.Variants.Single(v => v.VariantId == Base);
        var delayed = run.Variants.Single(v => v.VariantId == P2);
        var crossings = baseline.Crossings.Select(c => c.BarSeq).ToHashSet();
        output.WriteLine($"baseline: opp={baseline.Opportunities} opened={baseline.TradesOpened}; p2: opp={delayed.Opportunities} opened={delayed.TradesOpened}; crossings={baseline.Crossings.Count} / p2 crossings={delayed.Crossings.Count}");

        // The raw signal state machine is the same, so both variants see the same crossings.
        Assert.Equal(baseline.Crossings.Select(c => (c.BarSeq, c.To)), delayed.Crossings.Select(c => (c.BarSeq, c.To)));
        Assert.True(delayed.Opportunities <= baseline.Opportunities + delayed.Crossings.Count);
        foreach (var trade in delayed.Trades)
        {
            var trace = trade.Entry;
            Assert.NotNull(trace);
            Assert.True(trace!.Causal);
            // The opportunity is created at the second confirming bar: the bar before it is the crossing bar (the entry is never decided on it).
            Assert.Contains(trace.SignalBarSeq - 1, crossings);
            var crossing = baseline.Crossings.Single(c => c.BarSeq == trace.SignalBarSeq - 1);
            Assert.True(trace.OpportunityCreatedAtUtc > crossing.BarAvailableAt);
            Assert.True(trace.IntentAtUtc > crossing.BarAvailableAt);
        }
    }

    [Fact]
    public void ThePairRun_IsDeterministic()
    {
        var again = SessionRunner.Run(Freeze, SyntheticSession.Translator(Freeze), Rows, ResearchMatrix.PersistencePair(), "synthetic-pair");

        Assert.Equal(JsonSerializer.Serialize(Pair.Value.Result), JsonSerializer.Serialize(again.Result));
    }
}
