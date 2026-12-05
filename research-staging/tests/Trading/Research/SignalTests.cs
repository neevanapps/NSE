using NiftySignal.Trading.Core.Instruments;
using NiftySignal.Trading.Research;

namespace NiftySignal.Tests.Trading.Research;

public class SignalStateMachineTests
{
    private static List<SignalState> Run(ReferenceMode mode, params double?[] values)
    {
        var machine = new SignalStateMachine(mode);
        return values.Select(v => machine.Step(true, true, v, out _)).ToList();
    }

    [Fact]
    public void ZeroReference_IsTheSignOfTheLevel_AndExactEqualityIsNeutral()
    {
        var states = Run(ReferenceMode.Zero, 1.5, -0.2, 0d, 0.0000001);

        Assert.Equal(new[] { SignalState.Positive, SignalState.Negative, SignalState.Neutral, SignalState.Positive }, states);
    }

    [Fact]
    public void Prev10_IsUndefinedUntilTenPriorValidReadingsExist_ThenComparesWithTheirMean_ExcludingTheCurrentOne()
    {
        var values = Enumerable.Range(1, 10).Select(i => (double?)i).Append(5.5).Append(5.5000001).Append(1_000d).ToArray();   // mean of 1..10 is exactly 5.5

        var states = Run(ReferenceMode.Prev10, values);

        Assert.All(states.Take(10), s => Assert.Equal(SignalState.Undefined, s));
        Assert.Equal(SignalState.Neutral, states[10]);       // 5.5 vs mean(1..10) = 5.5: exactly equal
        Assert.Equal(SignalState.Negative, states[11]);      // reference is now 2..10 and 5.5: (54 + 5.5) / 10 = 5.95, and 5.5000001 is below it
    }

    [Fact]
    public void Prev10_UsesOnlyTheLastTenReadings_SoTheReferenceMovesWithTheWindow()
    {
        var machine = new SignalStateMachine(ReferenceMode.Prev10);
        for (var i = 1; i <= 10; i++)
        {
            machine.Step(true, true, i, out _);
        }

        var eleventh = machine.Step(true, true, 6d, out var ref11);          // reference = mean(1..10) = 5.5
        var twelfth = machine.Step(true, true, 6d, out var ref12);           // reference = mean(2..10, 6) = (54 + 6) / 10 = 6.0

        Assert.Equal(5.5, ref11);
        Assert.Equal(SignalState.Positive, eleventh);
        Assert.Equal(6.0, ref12);
        Assert.Equal(SignalState.Neutral, twelfth);
    }

    [Fact]
    public void SinceOpen_UsesEveryPriorValidReading_Prev15NeedsFifteen()
    {
        var sinceOpen = new SignalStateMachine(ReferenceMode.SinceOpen);
        var prev15 = new SignalStateMachine(ReferenceMode.Prev15);
        SignalState lastSince = default;
        SignalState lastPrev15 = default;
        double? sinceReference = null;
        var undefinedPrev15 = 0;
        for (var i = 1; i <= 20; i++)
        {
            lastSince = sinceOpen.Step(true, true, i, out sinceReference);
            lastPrev15 = prev15.Step(true, true, i, out _);
            if (lastPrev15 == SignalState.Undefined)
            {
                undefinedPrev15++;
            }
        }

        Assert.Equal(SignalState.Positive, lastSince);
        Assert.Equal(10d, sinceReference);          // mean of 1..19
        Assert.Equal(15, undefinedPrev15);
        Assert.Equal(SignalState.Positive, lastPrev15);
    }

    [Fact]
    public void InvalidBars_AreSkipped_AreNeverAddedToAHistory_AndGiveNoSignal()
    {
        var machine = new SignalStateMachine(ReferenceMode.Prev10);
        for (var i = 1; i <= 10; i++)
        {
            machine.Step(true, true, i, out _);
        }

        Assert.Equal(SignalState.Undefined, machine.Step(true, false, 100d, out _));          // invalid bar
        Assert.Equal(SignalState.Undefined, machine.Step(true, true, null, out _));           // metric missing
        Assert.Equal(SignalState.Undefined, machine.Step(true, true, double.NaN, out _));
        Assert.Equal(SignalState.Undefined, machine.Step(false, true, 100d, out _));          // before the signal start
        Assert.Equal(10, machine.ValidReadings);

        var next = machine.Step(true, true, 6d, out var reference);

        Assert.Equal(5.5, reference);
        Assert.Equal(SignalState.Positive, next);
    }

    [Fact]
    public void TheSignal_IsCausal_AppendingFutureReadingsNeverChangesAPastState()
    {
        var rng = new Random(11);
        var values = Enumerable.Range(0, 80).Select(_ => (double?)Math.Round((rng.NextDouble() - 0.5) * 10, 3)).ToArray();

        foreach (var mode in Enum.GetValues<ReferenceMode>())
        {
            var full = Run(mode, values);
            for (var cut = 1; cut < values.Length; cut += 7)
            {
                Assert.Equal(full.Take(cut), Run(mode, values.Take(cut).ToArray()));
            }
        }
    }

    [Theory]
    [InlineData(SignalState.Positive, Interpretation.Continuation, OptionSide.Call)]
    [InlineData(SignalState.Negative, Interpretation.Continuation, OptionSide.Put)]
    [InlineData(SignalState.Positive, Interpretation.Reversal, OptionSide.Put)]
    [InlineData(SignalState.Negative, Interpretation.Reversal, OptionSide.Call)]
    public void TheInterpretation_MapsAStateToAnOptionSide(SignalState state, Interpretation interpretation, OptionSide expected)
        => Assert.Equal(expected, SignalRules.SideOf(state, interpretation));

    [Theory]
    [InlineData(SignalState.Undefined)]
    [InlineData(SignalState.Neutral)]
    public void UndefinedAndNeutralStates_AskForNothing_InEitherInterpretation(SignalState state)
    {
        Assert.Null(SignalRules.SideOf(state, Interpretation.Continuation));
        Assert.Null(SignalRules.SideOf(state, Interpretation.Reversal));
    }

    [Fact]
    public void TheFrozenMatrix_HasThirtyTwoDistinctVariants_AndNoStraddleResidualTrade()
    {
        var matrix = ResearchMatrix.Frozen();

        Assert.Equal(32, matrix.Count);
        Assert.Equal(32, matrix.Select(v => v.Id).Distinct().Count());
        Assert.DoesNotContain(matrix, v => v.Metric == ResearchMetric.StraddleResidualPct);
        Assert.All(matrix, v =>
        {
            var spec = v.ToSpec();
            Assert.Null(spec.Exit.TradeSlPct);
            Assert.Null(spec.Exit.Tp1Pct);
            Assert.Null(spec.Exit.FinalTpPct);
            Assert.Null(spec.DailySl);
            Assert.Equal(650, ((NiftySignal.Trading.Core.Sizing.FixedQuantitySpec)spec.Sizing).Units);
        });
    }
}
