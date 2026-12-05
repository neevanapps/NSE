using NiftySignal.Tests.Trading.Adapters;
using NiftySignal.Trading.Adapters;
using NiftySignal.Trading.Research;

namespace NiftySignal.Tests.Trading.Research;

/// <summary>Causal-chain, re-centre and straddle-study checks on the SYNTHETIC session (machinery only; no market meaning).</summary>
public class AuditTests
{
    private static readonly IReadOnlyList<SourceTick> Rows = SyntheticSession.Rows(new SyntheticSession.Options
    {
        Windows = new[] { (SyntheticSession.Ist(9, 15), SyntheticSession.Ist(11, 15)) },
    });

    private static readonly SessionFreeze Freeze = SyntheticSession.Freeze(Rows);
    private static readonly Lazy<SessionRun> Matrix = new(() => SessionRunner.Run(Freeze, SyntheticSession.Translator(Freeze), Rows, ResearchMatrix.Frozen(), "synthetic"));

    [Fact]
    public void EveryEntryAndEverySignalExit_HasAnAuditableCausalChain_WithNoSameBarFill()
    {
        var result = Matrix.Value.Result;
        var entries = result.Variants.SelectMany(v => v.Trades.Select(t => (v.VariantId, t.Entry))).ToList();
        var exits = result.Variants.SelectMany(v => v.ExitTraces.Select(e => (v.VariantId, Trace: e))).ToList();

        Assert.NotEmpty(entries);
        Assert.All(entries, e => Assert.NotNull(e.Entry));
        Assert.All(entries, e =>
        {
            var t = e.Entry!;
            Assert.True(t.Causal, $"{e.VariantId} {t.OpportunityId}");
            Assert.True(t.FillAtUtc > t.SignalBarAvailableAtUtc, "the entry fill must be strictly after the signal bar became available");
            Assert.True(t.FillAtUtc > t.IntentAtUtc, "the fill must follow the intent by the execution latency");
            Assert.True(t.IntentQuoteAvailableAtUtc <= t.IntentAtUtc);
        });
        Assert.NotEmpty(exits);
        Assert.All(exits, e =>
        {
            Assert.True(e.Trace.Causal, $"{e.VariantId} {e.Trace.PositionId}: {e.Trace.Note}");
            Assert.True(e.Trace.RequestedAtUtc >= e.Trace.SignalBarAvailableAtUtc);
            Assert.All(e.Trace.FillAtUtc, f => Assert.True(f > e.Trace.SignalBarAvailableAtUtc, "no fill at or before the signal bar's availability"));
            Assert.All(e.Trace.FillAtUtc, f => Assert.True(e.Trace.FirstAttemptAtUtc is { } first && f >= first));
        });
        Assert.Contains(exits, e => e.Trace.FillAtUtc.Count > 0);
        Assert.Contains("entries 0, exits 0", string.Join(" ", result.Notes), StringComparison.Ordinal);
    }

    [Fact]
    public void TheBandContext_IsRecorded_AndCrossingsCarryTheRecentreFlags()
    {
        var run = Matrix.Value;

        Assert.Contains(run.MetricRows, r => r.BandCenterStrike is not null);
        var crossings = run.Result.Variants.SelectMany(v => v.Crossings).ToList();
        Assert.NotEmpty(crossings);
        Assert.All(crossings, c => Assert.True(c.To is "Positive" or "Negative"));
        Assert.All(crossings, c => Assert.Equal(c.BandRolledAtBar || c.RollsInRollingWindow > 0 || c.RollsInReference > 0, c.AffectedByRecentre));
        var others = run.Result.Variants.Where(v => v.Metric != nameof(ResearchMetric.RelativeRollingStrictRatio)).SelectMany(v => v.Trades);
        Assert.All(others, t => Assert.Null(t.SignalAffectedByRecentre));
    }

    private static MetricRow Row(int minute, double close, double? straddle)
        => new(minute, new DateTimeOffset(2026, 9, 22, 3, 45, 0, TimeSpan.Zero).AddMinutes(minute), true, true, true, null, straddle, null, null, null, null, null, close, close + 1, close - 1, null, false, 0);

    [Fact]
    public void TheStraddleStudy_NeverShortensAHorizon_AndNeverInventsADirection()
    {
        // 09:15 IST = 03:45 UTC; bars every minute; 15:10 IST = 09:40 UTC = minute 355.
        var rows = Enumerable.Range(0, 400).Select(m => Row(m, 23_900 + m, 1.0 + (m % 7) * 0.1)).ToList();

        Assert.Equal(15, StraddleStudy.ForwardIndex(rows, 0, 15));
        Assert.Equal(60, StraddleStudy.ForwardIndex(rows, 0, 60));
        Assert.Equal(-1, StraddleStudy.ForwardIndex(rows, 300, 60));          // would end after 15:10 IST
        Assert.Equal(-1, StraddleStudy.ForwardIndex(rows, 399, 15));          // beyond the data

        var study = StraddleStudy.Compute("2026-09-22", true, rows);

        Assert.NotEmpty(study.Cells);
        Assert.All(study.Cells, c => Assert.True(c.State is "Positive" or "Negative" or "Neutral" or "Any"));
        var any = study.Cells.Single(c => c is { Reference: "Zero", State: "Any", Scope: "AllBars", HorizonMinutes: 15 });
        Assert.Equal(study.Cells.Where(c => c is { Reference: "Zero", Scope: "AllBars", HorizonMinutes: 15 } && c.State != "Any").Sum(c => c.N), any.N);
        Assert.InRange(any.SumAbsMoveBps / any.N, 6.2, 6.4);                // the futures rises 1 point a minute: 15 points on about 23,900 is about 6.3 bps
        Assert.Contains("no direction", StraddleStudy.Markdown(new[] { study }), StringComparison.Ordinal);
    }

    [Fact]
    public void TheAuditAndPerSessionOutputs_CoverEveryVariant()
    {
        var sessions = new[] { Matrix.Value.Result };

        var audit = ResearchAudit.Markdown(sessions);
        var csv = ResearchAudit.PerSessionCsv(sessions);

        Assert.Contains("Causality audit", audit, StringComparison.Ordinal);
        Assert.Contains("basket re-centres", audit, StringComparison.Ordinal);
        Assert.Equal(1 + 32, csv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        var metrics = MetricCsv.Render(Matrix.Value.MetricRows);
        Assert.Equal(1 + Matrix.Value.MetricRows.Count, metrics.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }
}
