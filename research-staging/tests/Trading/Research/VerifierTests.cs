using NiftySignal.AdaptiveObserver;
using NiftySignal.Tests.Trading.Adapters;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Research;
using Xunit.Abstractions;

namespace NiftySignal.Tests.Trading.Research;

/// <summary>The independent verifier is itself tested on the synthetic session, where every reported value must be reproduced from the raw rows.</summary>
public class VerifierTests(ITestOutputHelper output)
{
    private static readonly IReadOnlyList<SourceTick> Rows = SyntheticSession.Rows(new SyntheticSession.Options
    {
        Windows = new[] { (SyntheticSession.Ist(9, 15), SyntheticSession.Ist(11, 15)) },
    });

    private static readonly SessionFreeze Freeze = SyntheticSession.Freeze(Rows);

    private static (IReadOnlyList<VerifyLine> Lines, IReadOnlyList<long> Sample, AdaptiveEventTranslator Translator) RunVerifier(IReadOnlyList<SourceTick> rows, double? perturbOptionMid = null)
    {
        var translator = new AdaptiveEventTranslator(Freeze, SyntheticSession.Translator(Freeze));
        var anchorTokens = Freeze.ResidualAnchor!.Calls.Concat(Freeze.ResidualAnchor.Puts).Select(c => c.Instrument.Token).ToHashSet(StringComparer.Ordinal);
        var future = new List<SourceTick>();
        var options = anchorTokens.ToDictionary(t => t, _ => new List<SourceTick>(), StringComparer.Ordinal);
        var metrics = new Dictionary<long, BarMetrics>();
        void Collect(IEnumerable<TranslatedGroup> groups)
        {
            foreach (var bar in groups.SelectMany(g => g.Bars))
            {
                metrics[bar.Event.BarSeq] = bar.Metrics;
            }
        }

        foreach (var row in rows)
        {
            translator.Offer(row);
            if (row.Token == Freeze.FutureToken)
            {
                future.Add(row);
            }
            else if (anchorTokens.Contains(row.Token))
            {
                var kept = perturbOptionMid is { } p && row.Bid > 0m ? row with { Bid = row.Bid + (decimal)p, Ask = row.Ask + (decimal)p } : row;
                options[row.Token].Add(kept);
            }

            Collect(translator.Release());
        }

        Collect(translator.Finish());
        var sample = IndependentVerifier.SampleBars(translator.FutureBars, Freeze.SignalStartUtc);
        var quarantined = translator.Quarantines.Select(q => q.Id).ToHashSet();
        return (IndependentVerifier.Verify(Freeze, translator.FutureBars, metrics, future, options, sample, quarantined), sample, translator);
    }

    [Fact]
    public void EveryReportedValue_IsReproducedFromTheRawRows_OnTheSyntheticSession()
    {
        var (lines, sample, _) = RunVerifier(Rows);

        Assert.True(sample.Count >= 5, $"only {sample.Count} sample bars");
        foreach (var l in lines)
        {
            output.WriteLine($"bar {l.BarSeq}: {l.Check}: reported {l.Reported:R} recomputed {l.Recomputed:R} diff {l.AbsDiff:E2} {(l.Pass ? "PASS" : "FAIL")} {l.Note}");
        }

        Assert.All(lines, l => Assert.True(l.Pass, $"bar {l.BarSeq}: {l.Check}: {l.Reported} vs {l.Recomputed} ({l.Note})"));
        Assert.Contains(lines, l => l.Check.StartsWith("CE residual %", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Check.StartsWith("futures rolling return", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Note.StartsWith("NOT recomputed", StringComparison.Ordinal));
    }

    [Fact]
    public void ACorruptedRawQuote_IsCaughtByTheVerifier()
    {
        var (lines, _, _) = RunVerifier(Rows, perturbOptionMid: 3.0);

        Assert.Contains(lines, l => !l.Pass && l.Check.Contains("residual", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TheOwnPricing_AgreesWithTheObserversPricing_ToSixDecimals()
    {
        foreach (var (s, k, t, vol) in new[] { (23_900d, 23_900d, 0.01, 0.15), (23_900d, 24_100d, 0.02, 0.18), (23_900d, 23_700d, 0.003, 0.25) })
        {
            foreach (var call in new[] { true, false })
            {
                var mine = IndependentVerifier.Price(call, s, k, t, 0.065, vol);
                var theirs = AdaptiveResearchPricing.Price(call ? NiftySignal.Domain.Enums.OptionType.Call : NiftySignal.Domain.Enums.OptionType.Put, s, k, t, 0.065, vol);
                Assert.Equal(theirs, mine, 6);
                var iv = IndependentVerifier.SolveIv(call, mine, s, k, t, 0.065);
                Assert.NotNull(iv);
                Assert.Equal(vol, iv!.Value, 6);
            }
        }
    }
}
