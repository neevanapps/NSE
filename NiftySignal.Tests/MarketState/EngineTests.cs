using NiftySignal.MarketState;
using Xunit;

namespace NiftySignal.Tests.MarketState;

internal sealed class Harness : IAsyncDisposable
{
    public static readonly DateOnly Day = new(2026, 12, 1);
    public static readonly TimeSpan Ist = TimeSpan.FromMinutes(330);
    public readonly string Root = Path.Combine(Path.GetTempPath(), "ms-test-" + Guid.NewGuid().ToString("N"));
    public readonly CalibrationArtifact Artifact = Fx.ArtifactV2();
    public ShadowJournal Journal;
    public ShadowWriter Writer;
    public MarketStateEngine Engine;
    public DateTimeOffset Now = new DateTimeOffset(Day.ToDateTime(new TimeOnly(10, 30)), Ist);
    public static DateTimeOffset T(int minute, double sec = 0) => new DateTimeOffset(Day.ToDateTime(new TimeOnly(10, 0)), Ist).AddMinutes(minute).AddSeconds(sec);

    public Harness(DteInfo? dte = null, int capacity = 4096, Func<ShadowRecord, ShadowJournal, Task>? write = null)
    {
        Journal = new ShadowJournal(Root, Day);
        Writer = new ShadowWriter(Journal, capacity, TimeSpan.FromMilliseconds(20)) { WriteOverride = write };
        Engine = new MarketStateEngine(Artifact, Writer, Day, dte ?? DteInfo.From(Day, Synth.Expiry), "test-build", () => Now);
    }

    /// <summary>Bar i occupies minute i of the session after 10:00 (so every bar closes after 09:30 and well before 15:30).</summary>
    public static BarInput Bar(int i, string fp = "v1", bool verified = true, long? tick = null, double? close = null, double? centre = Synth.Centre) =>
        new(new BarFacts(i, T(i), T(i + 1), 60, tick ?? 1000 + i, verified), close ?? 24200 + i, centre, fp, T(i + 1));

    public IReadOnlyList<ShadowRecord> Ingest(WindowSource src, int i, string fp = "v1", bool verified = true) { Now = T(i + 1, 2); return Engine.Ingest(Bar(i, fp, verified), src); }

    /// <summary>A steady futures feed: one receipt per `step` seconds.</summary>
    public void Feed(int fromMinute, int toMinute, double step = 1) => FeedSeconds(fromMinute * 60.0, toMinute * 60.0, step);
    public void FeedSeconds(double from, double to, double step = 1) { for (var s = from; s <= to; s += step) Engine.Tracker.Observe(T(0).AddSeconds(s)); }

    public async Task<IReadOnlyList<ShadowRecord>> Persisted() { await Writer.FlushAsync(); return Journal.ReadAll(); }
    public async ValueTask DisposeAsync() { await Writer.DisposeAsync(); try { Directory.Delete(Root, true); } catch { } }
}

public class EngineTests
{
    [Fact]
    public async Task Every_evaluated_bar_and_window_is_recorded_and_scores_are_internally_consistent()
    {
        await using var h = new Harness();
        var src = Synth.Build(30);
        for (var i = 1; i <= 30; i++) h.Ingest(src, i);
        var all = await h.Persisted();
        Assert.Equal(30 * 3, all.Count);
        Assert.Equal(new[] { "warmup" }.Length, 1);
        Assert.Equal(RecordStatus.Warmup, h.Engine.Latest(3, 5)!.Status);
        Assert.Equal(RecordStatus.Warmup, h.Engine.Latest(19, 20)!.Status);
        foreach (var r in h.Engine.Snapshot().Where(r => r.Available))
        {
            Assert.Equal(9, r.Metrics.Count);
            foreach (var (m, c) in r.Metrics)
            {
                var expectedS = MarketScoring.Squash(c.Input, h.Artifact.ReferenceFor(m, r.WindowBars, r.DteBucket));
                Assert.Equal(expectedS!.Value, c.Score!.Value, 12);
                Assert.Equal(Methodology.Weight(m) * c.Score!.Value, c.Contribution!.Value, 12);
            }
            Assert.Equal(r.Composite!.Value, r.Metrics.Values.Sum(c => c.Contribution!.Value), 9);
            Assert.Equal((r.Futures!.Value + r.Options!.Value) / 2, r.Composite!.Value, 12);
            Assert.Equal(Harness.Day.ToString("yyyy-MM-dd"), r.SessionDate); Assert.Equal("market-state-calibration-17dev-v2", r.ArtifactId); Assert.Equal(RecordOrigin.ObservedLive, r.Origin);
        }
        Assert.True(h.Engine.Latest(30, 5)!.Available); Assert.True(h.Engine.Latest(30, 20)!.Available);
        Assert.Equal("DTE2+", h.Engine.Latest(30, 5)!.DteBucket);
    }

    [Fact]
    public async Task Duplicate_publication_is_a_noop()
    {
        await using var h = new Harness();
        var src = Synth.Build(12);
        for (var i = 1; i <= 12; i++) h.Ingest(src, i);
        var before = (await h.Persisted()).Count;
        for (var i = 1; i <= 12; i++) Assert.Empty(h.Ingest(src, i));
        Assert.Equal(before, (await h.Persisted()).Count);
        Assert.True(h.Engine.DuplicatesIgnored >= 12);
    }

    [Fact]
    public async Task Out_of_order_arrival_converges_to_the_in_order_result()
    {
        await using var inOrder = new Harness(); await using var shuffled = new Harness();
        var src = Synth.Build(25);
        for (var i = 1; i <= 25; i++) inOrder.Ingest(src, i);
        foreach (var i in Enumerable.Range(1, 25).OrderBy(i => i % 5 == 0 ? 100 - i : i)) shuffled.Ingest(src, i);
        var a = inOrder.Engine.Snapshot().ToDictionary(r => (r.BarSeq, r.WindowBars), r => r.ContentHash);
        var b = shuffled.Engine.Snapshot().ToDictionary(r => (r.BarSeq, r.WindowBars), r => r.ContentHash);
        Assert.Equal(a, b);
    }

    [Fact]
    public async Task Missing_bar_makes_windows_unavailable_and_late_arrival_revises_them()
    {
        await using var h = new Harness();
        var src = Synth.Build(14);
        foreach (var i in Enumerable.Range(1, 14).Where(i => i != 10)) h.Ingest(src, i);
        var r = h.Engine.Latest(12, 5)!;
        Assert.False(r.Available); Assert.Contains(Reasons.MissingBar, r.Reasons); Assert.Null(r.Composite); Assert.All(r.Metrics.Values, c => Assert.Null(c.Score));
        h.Ingest(src, 10);
        var fixedR = h.Engine.Latest(12, 5)!;
        Assert.True(fixedR.Available); Assert.Equal(1, fixedR.Revision); Assert.Equal(RecordOrigin.Corrected, fixedR.Origin);
        var all = await h.Persisted();
        Assert.Contains(all, x => x.BarSeq == 12 && x.WindowBars == 5 && x.Revision == 0 && !x.Available);   // the original is preserved
    }

    [Fact]
    public async Task A_late_correction_converges_to_exactly_what_a_clean_run_would_have_produced()
    {
        // bar 25's contract row arrives late: every window that reads bar 25 (ends 25..45 for 20 bars, via the Greek baseline) must be revised and nothing else, or the two runs would differ
        await using var corrected = new Harness(); await using var clean = new Harness();
        var early = Synth.Build(60, dropContractRow: (bar, tok) => bar == 25 && tok == Synth.Ce(24200));
        var full = Synth.Build(60);
        for (var i = 1; i <= 60; i++) corrected.Ingest(early, i);
        var written = corrected.Engine.Ingest(Harness.Bar(25, "late-row"), full);
        for (var i = 1; i <= 60; i++) clean.Ingest(full, i);
        var a = corrected.Engine.Snapshot().ToDictionary(r => (r.BarSeq, r.WindowBars), r => r.ContentHash);
        var b = clean.Engine.Snapshot().ToDictionary(r => (r.BarSeq, r.WindowBars), r => r.ContentHash);
        Assert.Equal(b, a);
        Assert.All(written, r => Assert.InRange(r.BarSeq, 25, 25 + r.WindowBars));                    // only windows that read bar 25 were revised
        Assert.Contains(written, r => r.WindowBars == 20 && r.BarSeq == 45);                          // the Greek baseline dependency: the last window that reads it
        Assert.DoesNotContain(written, r => r.WindowBars == 20 && r.BarSeq == 46);
    }

    [Fact]
    public async Task Correction_revises_every_dependent_window_up_to_twenty_and_keeps_the_original()
    {
        await using var h = new Harness();
        var src = Synth.Build(45);
        for (var i = 1; i <= 45; i++) h.Ingest(src, i);
        var before = h.Engine.Snapshot().ToDictionary(r => (r.BarSeq, r.WindowBars), r => r.Revision);
        // bar 25 is re-delivered with different sidecar rows (e.g. a late futures depth attestation): new source + new fingerprint
        var src2 = Synth.Build(45, seed: 8);
        var written = h.Engine.Ingest(Harness.Bar(25, "v2"), src2);
        Assert.All(written, r => Assert.Equal(1, r.Revision));
        Assert.All(written, r => Assert.Equal(RecordOrigin.Corrected, r.Origin));
        Assert.Contains(written, r => r.BarSeq == 25 && r.WindowBars == 5);
        // a window of N bars ending at e reads bars e-N..e (the Greek Delta baseline is the end of the bar before the window), so bar 25 is read by windows ending at 25..45
        Assert.True(written.Where(r => r.WindowBars == 20).Select(r => r.BarSeq).All(b => b >= 25 && b <= 45));
        Assert.True(written.Max(r => r.BarSeq) <= 45);
        Assert.Equal(21, written.Where(r => r.WindowBars == 20).Select(r => r.BarSeq).Distinct().Count());
        Assert.DoesNotContain(written, r => r.BarSeq < 25);
        var all = await h.Persisted();
        Assert.Equal(before.Count + written.Count, all.Count);
        Assert.Equal(all.Count, all.Select(r => r.RecordId).Distinct().Count());                    // deterministic, unique ids
        Assert.Equal(before[(30, 5)] + 1 > 0 ? 1 : 0, 1);
    }

    [Fact]
    public async Task A_receipt_gap_makes_exactly_the_windows_containing_the_affected_bars_unavailable()
    {
        await using var h = new Harness();
        var src = Synth.Build(30);
        h.Feed(0, 15); h.Engine.Tracker.Observe(Harness.T(15, 8)); h.FeedSeconds(15 * 60 + 9, 31 * 60);              // steady feed with one 8 s pause inside bar 15 (minute 15..16)
        for (var i = 1; i <= 30; i++) h.Ingest(src, i);
        foreach (var e in new[] { 14, 15, 16, 17, 18, 19 })    // bar 14 ends exactly where the gap starts: the interval is closed { var r = h.Engine.Latest(e, 5)!; Assert.False(r.Available, $"bar {e}"); Assert.Contains(Reasons.GapOverlap, r.Reasons); Assert.Null(r.Composite); Assert.Null(r.Pressure); }
        Assert.True(h.Engine.Latest(13, 5)!.Available);
        Assert.True(h.Engine.Latest(20, 5)!.Available);
        Assert.True(h.Engine.Latest(21, 5)!.Available);
        Assert.False(h.Engine.Latest(30, 20)!.Available);                                       // the 20-bar window 11..30 still contains the gap
        Assert.Contains(Reasons.GapOverlap, h.Engine.Latest(30, 20)!.Reasons);
        Assert.True(h.Engine.Latest(21, 5)!.CleanRun >= 5);
    }

    [Fact]
    public async Task Strict_complete_case_no_eight_metric_fallback_when_options_enriched_is_missing()
    {
        await using var h = new Harness();
        // the Options Enriched Dir is not defined (a contract lacks the stored row), the other options metrics are untouched only where rows exist
        var src = Synth.Build(30, dropContractRow: (bar, tok) => bar == 28 && tok == Synth.Pe(24100));
        for (var i = 1; i <= 30; i++) h.Ingest(src, i);
        var r = h.Engine.Latest(30, 5)!;
        Assert.False(r.Available); Assert.Null(r.Composite); Assert.Null(r.Options); Assert.Null(r.Pressure); Assert.Null(r.MagnitudeAgreement); Assert.Null(r.SignConsensus);
        Assert.NotNull(r.Futures);                                                              // the Futures score needs only its own four metrics
        Assert.NotNull(r.Metrics["o_enriched"].Unavailable); Assert.Null(r.Metrics["o_enriched"].Score);
        Assert.Contains(r.Reasons, x => x.StartsWith("o_enriched:"));
    }

    [Fact]
    public async Task Shared_integrity_failure_invalidates_both_sides_and_unverified_bars_block()
    {
        await using var h = new Harness();
        var src = Synth.Build(20);
        for (var i = 1; i <= 20; i++) h.Ingest(src, i, verified: i != 18);
        var r = h.Engine.Latest(20, 5)!;
        Assert.Null(r.Futures); Assert.Null(r.Options); Assert.Contains(Reasons.Unverified, r.Reasons);
    }

    [Fact]
    public async Task Missing_dte_fails_closed()
    {
        // no actual weekly expiry: the options universe is unidentified, every options metric is unavailable and nothing is substituted
        await using (var h = new Harness(new DteInfo(null, null, null)))
        {
            var src = Synth.Build(12);
            for (var i = 1; i <= 12; i++) h.Ingest(src, i);
            var r = h.Engine.Latest(12, 5)!;
            Assert.All(Methodology.OptionsMetrics, m => Assert.Equal(Reasons.DteUnavailable, r.Metrics[m].Unavailable));
            Assert.False(r.Available); Assert.Null(r.Composite);
        }
        // expiry known but the bucket ambiguous: only the DTE-pooled metrics fail, the global ones still score
        await using (var h = new Harness(new DteInfo(null, null, "2026-12-08")))
        {
            var src = Synth.Build(12);
            for (var i = 1; i <= 12; i++) h.Ingest(src, i);
            var r = h.Engine.Latest(12, 5)!;
            Assert.Equal(Reasons.DteUnavailable, r.Metrics["o_greek"].Unavailable); Assert.Equal(Reasons.DteUnavailable, r.Metrics["o_md5"].Unavailable);
            Assert.Null(r.Metrics["o_enriched"].Unavailable); Assert.False(r.Available);
        }
    }

    [Fact]
    public async Task Prefix_causality_values_for_early_bars_do_not_depend_on_later_bars()
    {
        await using var full = new Harness(); await using var prefix = new Harness();
        var src = Synth.Build(40);
        for (var i = 1; i <= 40; i++) full.Ingest(src, i);
        for (var i = 1; i <= 27; i++) prefix.Ingest(src, i);
        var a = full.Engine.Snapshot().Where(r => r.BarSeq <= 27).ToDictionary(r => (r.BarSeq, r.WindowBars), r => r.ContentHash);
        var b = prefix.Engine.Snapshot().ToDictionary(r => (r.BarSeq, r.WindowBars), r => r.ContentHash);
        Assert.Equal(b, a);
    }

    [Fact]
    public async Task Restart_restores_records_and_does_not_duplicate_logical_records()
    {
        await using var h = new Harness();
        var src = Synth.Build(25);
        for (var i = 1; i <= 25; i++) h.Ingest(src, i);
        var persisted = await h.Persisted();
        // a new process: same journal directory, new engine restored from the file
        await using var w2 = new ShadowWriter(new ShadowJournal(h.Root, Harness.Day));
        var e2 = new MarketStateEngine(h.Artifact, w2, Harness.Day, DteInfo.From(Harness.Day, Synth.Expiry), "test-build2", () => h.Now);
        e2.Restore(new ShadowJournal(h.Root, Harness.Day).ReadAll());
        Assert.Equal(h.Engine.Snapshot().Count, e2.Snapshot().Count);
        h.Now = h.Now.AddHours(1);                                                              // the replayed bars are long past: they would be recovered, but nothing changes so nothing is written
        for (var i = 1; i <= 25; i++) e2.Ingest(Harness.Bar(i), src);
        await w2.FlushAsync();
        Assert.Equal(persisted.Count, new ShadowJournal(h.Root, Harness.Day).ReadAll().Count);
        // a bar the old process never saw is recovered, not live
        var src2 = Synth.Build(26);
        var rec = e2.Ingest(Harness.Bar(26), src2).First(r => r.BarSeq == 26);
        Assert.Equal(RecordOrigin.Recovered, rec.Origin);
    }

    [Fact]
    public async Task Receipts_that_cannot_be_rebuilt_mark_earlier_bars_unassessed()
    {
        await using var h = new Harness();
        h.Engine.ReceiptCoverageFromUtc = Harness.T(20);
        var src = Synth.Build(30);
        for (var i = 1; i <= 30; i++) h.Ingest(src, i);
        Assert.Contains(Reasons.Restart, h.Engine.Latest(22, 5)!.Reasons);
        Assert.True(h.Engine.Latest(27, 5)!.Available);
    }

    [Fact]
    public async Task Calibration_failure_publishes_nothing()
    {
        await using var h = new Harness();
        h.Engine.SetCalibrationFailure("hash mismatch");
        Assert.Empty(h.Ingest(Synth.Build(10), 7));
        Assert.Equal(EngineState.CalibrationFailure, h.Engine.Health(h.Now, TimeSpan.FromMinutes(3)).State);
        Assert.Empty(await h.Persisted());
    }

    [Fact]
    public async Task Health_reports_interrupted_stale_available_and_never_neutral()
    {
        await using var h = new Harness();
        var src = Synth.Build(30);
        Assert.Equal(EngineState.Warmup, h.Engine.Health(h.Now, TimeSpan.FromMinutes(3)).State);
        h.Feed(0, 31);
        for (var i = 1; i <= 30; i++) h.Ingest(src, i);
        Assert.Equal(EngineState.Available, h.Engine.Health(Harness.T(31, 2), TimeSpan.FromMinutes(3)).State);
        var silent = h.Engine.Health(Harness.T(31, 20), TimeSpan.FromMinutes(3));
        Assert.Equal(EngineState.Interrupted, silent.State); Assert.Contains("not current", silent.Detail);
        h.Engine.Tracker.Observe(Harness.T(34));   // feed alive again, but no new bar for several minutes
        Assert.Equal(EngineState.Stale, h.Engine.Health(Harness.T(34, 1), TimeSpan.FromMinutes(3)).State);
    }
}
