using System.Text.Json;
using NiftySignal.MarketState;
using Xunit;

namespace NiftySignal.Tests.MarketState;

/// <summary>Targeted closure tests: durable acknowledgement, fail-closed persistence, provenance and schema 2, live/recovered classification, event-group completeness, silence, Greek baseline.</summary>
public class PersistenceAckTests
{
    private static IngestResult Try(Harness h, WindowSource s, int i, ObservationContext? ctx = null, string fp = "v1")
    {
        h.Now = Harness.T(i + 1, 2);
        return h.Engine.TryIngest(Harness.Bar(i, fp), s, ctx ?? ObservationContext.Live);
    }

    private static Dictionary<(int, int), string> Latest(ShadowJournal j) => ShadowJournal.Latest(j.ReadAll()).ToDictionary(kv => kv.Key, kv => kv.Value.ContentHash);

    [Fact]
    public async Task Queue_saturation_refuses_new_work_shows_nothing_undurable_and_loses_nothing()
    {
        var gate = new TaskCompletionSource();
        await using var h = new Harness(capacity: 6, write: async (r, j) => { await gate.Task; j.Append(r); });
        var src = Synth.Build(30);
        var first = Try(h, src, 1); var second = Try(h, src, 2); var third = Try(h, src, 3);
        Assert.True(first.Complete); Assert.True(second.Complete);
        Assert.False(third.Complete); Assert.NotNull(third.Blocked);                                // no room: nothing computed, bar not registered
        Assert.Empty(h.Engine.DurableSnapshot());                                                   // accepted but not durable: nothing may be shown
        Assert.False(h.Engine.Knows(3));
        Assert.Equal(EngineState.PersistenceFailure, h.Engine.Health(h.Now, TimeSpan.FromMinutes(5)).State);
        Assert.True(h.Writer.Pending <= h.Writer.Capacity);                                         // bounded

        gate.SetResult(); await h.Writer.FlushAsync();
        Assert.Equal(6, h.Engine.DurableSnapshot().Count);
        for (var i = 3; i <= 30; i++)
        {
            var ctx = i == 3 ? ObservationContext.Recovery(RecoveryReason.PersistenceOutage) : ObservationContext.Live;
            IngestResult r; var tries = 0;
            do { r = Try(h, src, i, ctx); if (!r.Complete) await h.Writer.FlushAsync(); } while (!r.Complete && ++tries < 50);
            Assert.True(r.Complete);
        }
        await h.Writer.FlushAsync();
        await using var reference = new Harness();
        for (var i = 1; i <= 30; i++) reference.Ingest(src, i);
        await reference.Writer.FlushAsync();
        Assert.Equal(Latest(reference.Journal), Latest(h.Journal));                                  // identical content: every observation preserved
        var all = h.Journal.ReadAll();
        Assert.Equal(all.Count, all.Select(r => r.RecordId).Distinct().Count());                     // no duplicate lines
        Assert.All(all.Where(r => r.BarSeq <= 2), r => Assert.Equal(RecordOrigin.ObservedLive, r.Origin));
        Assert.All(all.Where(r => r.BarSeq == 3), r => { Assert.Equal(RecordOrigin.Recovered, r.Origin); Assert.Equal(RecoveryReason.PersistenceOutage, r.RecoveryReason); });
    }

    [Fact]
    public async Task Prolonged_io_failure_fails_closed_exposes_failure_and_recovers_without_loss()
    {
        var fail = true;
        await using var h = new Harness(capacity: 12, write: (r, j) => fail ? throw new IOException("volume offline") : Task.Run(() => j.Append(r)));
        var src = Synth.Build(20);
        Assert.True(Try(h, src, 1).Complete);                                                       // accepted into the bounded queue, not yet durable
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!h.Writer.Failing && DateTime.UtcNow < until) await Task.Delay(5);
        Assert.True(h.Writer.Failing);
        var blocked = Try(h, src, 2);
        Assert.False(blocked.Complete); Assert.Empty(blocked.Records);                              // fail closed: no new live score
        var health = h.Engine.Health(h.Now, TimeSpan.FromMinutes(5));
        Assert.Equal(EngineState.PersistenceFailure, health.State); Assert.Contains("failing", health.Detail);
        Assert.Equal(PersistenceState.Failed, h.Writer.Health.State);
        Assert.Empty(h.Engine.DurableSnapshot()); Assert.Empty(h.Journal.ReadAll());                // nothing shown, nothing acknowledged
        Assert.False(h.Engine.Knows(2));

        fail = false; await h.Writer.FlushAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, h.Journal.ReadAll().Count); Assert.Equal(3, h.Engine.DurableSnapshot().Count);
        Assert.True(Try(h, src, 2, ObservationContext.Recovery(RecoveryReason.PersistenceOutage)).Complete);
        await h.Writer.FlushAsync();
        Assert.All(h.Journal.ReadAll().Where(r => r.BarSeq == 2), r => Assert.Equal(RecordOrigin.Recovered, r.Origin));
        Assert.All(h.Journal.ReadAll().Where(r => r.BarSeq == 1), r => Assert.Equal(RecordOrigin.ObservedLive, r.Origin));   // already computed live before the failure: stays live, persisted late
    }

    [Fact]
    public async Task Failure_during_append_leaves_no_torn_line_and_the_retry_writes_the_record_exactly_once()
    {
        var failures = 0;
        await using var h = new Harness(write: (r, j) =>
        {
            if (failures < 3) { failures++; Directory.CreateDirectory(j.Directory); File.AppendAllText(j.ScoresPath, r.ToJsonLine()[..60]); throw new IOException("write interrupted"); }
            return Task.Run(() => j.Append(r));
        });
        var src = Synth.Build(8);
        for (var i = 1; i <= 4; i++) Assert.True(Try(h, src, i).Complete);
        await h.Writer.FlushAsync(TimeSpan.FromSeconds(10));
        var all = h.Journal.ReadAll(out var skipped);
        Assert.Equal(0, skipped); Assert.Equal(12, all.Count); Assert.Equal(12, all.Select(r => r.RecordId).Distinct().Count());
        Assert.All(File.ReadAllLines(h.Journal.ScoresPath), l => JsonDocument.Parse(l).Dispose());
    }

    [Fact]
    public async Task A_lost_acknowledgement_is_retried_without_duplicating_the_line()
    {
        var first = true;
        await using var h = new Harness(write: (r, j) => Task.Run(() => { j.Append(r); if (first) { first = false; throw new IOException("ack lost after the write"); } }));
        var src = Synth.Build(3);
        Assert.True(Try(h, src, 1).Complete);
        await h.Writer.FlushAsync(TimeSpan.FromSeconds(5));
        var all = h.Journal.ReadAll();
        Assert.Equal(3, all.Count); Assert.Equal(3, all.Select(r => r.RecordId).Distinct().Count());
        Assert.Equal(3, h.Writer.DurableSeq);
    }

    [Fact]
    public async Task Abnormal_termination_every_shown_record_is_durable_and_the_rest_is_reconstructed_as_recovered()
    {
        var gate = new TaskCompletionSource(); var written = 0;
        await using var h = new Harness(write: async (r, j) => { if (Interlocked.Increment(ref written) > 5) await gate.Task; j.Append(r); });
        var src = Synth.Build(6);
        for (var i = 1; i <= 4; i++) Assert.True(Try(h, src, i).Complete);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (h.Writer.DurableSeq < 5 && DateTime.UtcNow < until) await Task.Delay(5);
        var shown = h.Engine.DurableSnapshot();                                                     // what the Dashboard may publish at the moment of the crash
        Assert.Equal(5, shown.Count);
        gate.SetException(new IOException("process killed"));                                       // abnormal termination: the queued records never become durable
        await h.Writer.DisposeAsync();
        var onDisk = new ShadowJournal(h.Root, Harness.Day).ReadAll();
        Assert.Equal(5, onDisk.Count);
        Assert.True(shown.Select(r => r.RecordId).ToHashSet().SetEquals(onDisk.Select(r => r.RecordId)));   // every externally published observation is durably preserved

        await using var j2w = new ShadowWriter(new ShadowJournal(h.Root, Harness.Day));
        var e2 = new MarketStateEngine(h.Artifact, j2w, Harness.Day, DteInfo.From(Harness.Day, Synth.Expiry), "restart-build", () => h.Now);
        e2.Restore(onDisk);
        for (var i = 1; i <= 4; i++) { h.Now = Harness.T(i + 1, 2); Assert.True(e2.TryIngest(Harness.Bar(i), src, ObservationContext.Recovery(RecoveryReason.StartupReconciliation)).Complete); }
        await j2w.FlushAsync();
        var final = new ShadowJournal(h.Root, Harness.Day).ReadAll();
        Assert.Equal(12, final.Count); Assert.Equal(12, final.Select(r => r.RecordId).Distinct().Count());
        foreach (var r in final) if (onDisk.Any(o => o.RecordId == r.RecordId)) Assert.Equal(RecordOrigin.ObservedLive, r.Origin);                   // never re-labelled
        Assert.All(final.Where(r => onDisk.All(o => o.RecordId != r.RecordId)), r => { Assert.Equal(RecordOrigin.Recovered, r.Origin); Assert.Equal(RecoveryReason.StartupReconciliation, r.RecoveryReason); });
    }

    [Fact]
    public async Task A_partly_accepted_correction_is_not_committed_and_the_retry_is_not_suppressed_as_a_duplicate()
    {
        var block = false; var gate = new TaskCompletionSource();
        await using var h = new Harness(capacity: 20, write: async (r, j) => { if (block) await gate.Task; j.Append(r); });
        var bad = Synth.Build(30, dropContractRow: (bar, tok) => bar == 20 && tok == Synth.Ce(24200));
        var good = Synth.Build(30);
        for (var i = 1; i <= 30; i++) { Assert.True(Try(h, bad, i).Complete); await h.Writer.FlushAsync(); }
        block = true; h.Now = Harness.T(40);
        var res = h.Engine.TryIngest(Harness.Bar(20, "v2"), good, ObservationContext.Live);          // the late row arrives: windows of bars 20..39 are revised (more records than the queue holds)
        Assert.False(res.Complete);
        var committed = res.Records.Count;
        Assert.InRange(committed, 1, 21);                                                      // bounded: the queue plus the one record in flight
        gate.SetResult(); await h.Writer.FlushAsync();
        IngestResult again; var tries = 0;
        do { again = h.Engine.TryIngest(Harness.Bar(20, "v2"), good, ObservationContext.Live); if (!again.Complete) await h.Writer.FlushAsync(); } while (!again.Complete && ++tries < 50);
        Assert.True(again.Complete); Assert.NotEmpty(again.Records);                                // not suppressed: the rejected revisions are produced now
        await h.Writer.FlushAsync();
        await using var reference = new Harness();
        for (var i = 1; i <= 30; i++) reference.Ingest(bad, i);
        reference.Now = Harness.T(40); reference.Engine.Ingest(Harness.Bar(20, "v2"), good); await reference.Writer.FlushAsync();
        Assert.Equal(Latest(reference.Journal), Latest(h.Journal));
        var all = h.Journal.ReadAll(); Assert.Equal(all.Count, all.Select(r => r.RecordId).Distinct().Count());
    }
}

public class ProvenanceTests
{
    [Fact]
    public async Task Records_carry_schema2_provenance_and_every_Utc_field_is_an_actual_UTC_instant()
    {
        await using var h = new Harness();
        var src = Synth.Build(8);
        for (var i = 1; i <= 8; i++)
        {
            h.Now = Harness.T(i + 1, 2);
            h.Engine.TryIngest(Harness.Bar(i) with { Source = new SourceRef($"42:{i}", 900 + i, 1000 + i, Harness.T(i + 1, 1)) }, src, ObservationContext.Live);
        }
        await h.Writer.FlushAsync();
        var recs = h.Journal.ReadAll();
        var r = recs.Last(x => x.WindowBars == 5);
        Assert.Equal(2, r.SchemaVersion); Assert.Equal("42:8", r.SourcePublicationId); Assert.Equal(908, r.SourceBarRowId); Assert.Equal(1008, r.SourceLastTickId);
        Assert.Equal(AvailabilityKind.Observed, r.SourceAvailabilityKind); Assert.NotNull(r.SourcePublishedAtUtc); Assert.NotNull(r.SourceFirstSeenUtc);
        Assert.NotNull(r.ComputedAtUtc); Assert.NotNull(r.PersistedAtUtc); Assert.Equal(h.Artifact.Identity.FileSha256, r.ArtifactFileSha256); Assert.Equal(h.Artifact.Identity.BodySha256, r.ArtifactBodySha256);
        Assert.Equal(DataSources.ObserverDatabase, r.DataSource); Assert.Equal(RecordOrigin.ObservedLive, r.RootOrigin); Assert.Null(r.Supersedes); Assert.True(r.SourceEventGroupProven);
        foreach (var line in File.ReadAllLines(h.Journal.ScoresPath))
        {
            using var d = JsonDocument.Parse(line);
            Assert.False(d.RootElement.TryGetProperty("key", out _)); Assert.False(d.RootElement.TryGetProperty("available", out _));
            foreach (var p in d.RootElement.EnumerateObject().Where(p => p.Name.EndsWith("Utc", StringComparison.Ordinal) && p.Value.ValueKind == JsonValueKind.String))
                Assert.EndsWith("Z", p.Value.GetString());
        }
        using var any = JsonDocument.Parse(File.ReadAllLines(h.Journal.ScoresPath)[0]);
        Assert.True(any.RootElement.TryGetProperty("barEndAvailableAtUtc", out var be)); Assert.EndsWith("Z", be.GetString());
    }

    [Fact]
    public async Task A_missing_source_timestamp_is_explicit_and_never_invented()
    {
        await using var h = new Harness();
        var src = Synth.Build(3);
        h.Now = Harness.T(2, 2); h.Engine.TryIngest(Harness.Bar(1), src, ObservationContext.Live);   // no SourceRef: first-seen unknown
        await h.Writer.FlushAsync();
        var r = h.Journal.ReadAll().First();
        Assert.Null(r.SourceFirstSeenUtc); Assert.Null(r.SourcePublicationId); Assert.Null(r.SourceBarRowId);
        using var d = JsonDocument.Parse(File.ReadAllLines(h.Journal.ScoresPath)[0]);
        Assert.Equal(JsonValueKind.Null, d.RootElement.GetProperty("sourceFirstSeenUtc").ValueKind);
    }

    [Fact]
    public async Task Publication_marker_is_written_after_durability_and_a_fixture_journal_refuses_production_data()
    {
        await using var h = new Harness();
        var src = Synth.Build(3);
        h.Ingest(src, 1); await h.Writer.FlushAsync();
        var ids = h.Engine.DurableSnapshot().Select(r => r.RecordId).ToList();
        var at = Harness.T(5);
        Assert.True(h.Journal.MarkPublished(ids, at));
        var pubs = h.Journal.ReadPublications();
        Assert.Equal(ids.Count, pubs.Count); Assert.All(pubs.Values, v => Assert.Equal(at, v));
        var id = h.Artifact.Identity;
        var fixtureMeta = new SessionMeta(1, "2026-12-01", id.ArtifactId, id.BodySha256, id.FileSha256, id.MethodologyId, "b", 7, "DTE2+", "2026-12-08", at, DataSources.Fixture);
        var j = new ShadowJournal(Path.Combine(h.Root, "other"), Harness.Day);
        j.Pin(fixtureMeta);
        Assert.Throws<PinMismatchException>(() => j.Pin(fixtureMeta with { DataSource = DataSources.ObserverDatabase }));
        Assert.Throws<PinMismatchException>(() => new ShadowJournal(Path.Combine(h.Root, "other"), Harness.Day).Pin(fixtureMeta with { DataSource = DataSources.ObserverDatabase }));
    }
}

public class LiveRecoveredClassificationTests
{
    private static IngestResult Ingest(Harness h, WindowSource s, int i, ObservationContext ctx, string fp = "v1") { h.Now = Harness.T(i + 1, 2); return h.Engine.TryIngest(Harness.Bar(i, fp), s, ctx); }

    [Fact]
    public async Task A_restart_shorter_than_90_seconds_still_classifies_missed_bars_as_recovered_and_later_bars_as_live()
    {
        await using var h = new Harness();
        var src = Synth.Build(6);
        var chain = new ObservationContinuity();                                                    // process just started
        var t0 = Harness.T(3, 30); chain.BeginCycle(t0);
        // bar 2 was published 20 s before this process began watching (a restart gap of 20 s, far below 90 s)
        var missed = chain.ContextFor(Harness.T(3, 10), Harness.T(3, 12));
        Assert.False(missed.LiveEligible); Assert.Equal(RecoveryReason.StartupReconciliation, missed.RecoveryReason);
        h.Now = Harness.T(3, 31);
        var r = h.Engine.TryIngest(Harness.Bar(2), src, missed).Records.First();
        Assert.Equal(RecordOrigin.Recovered, r.Origin); Assert.Equal(RecoveryReason.StartupReconciliation, r.RecoveryReason);
        Assert.True((h.Now - r.SourcePublishedAtUtc!.Value).TotalSeconds < 90);                       // it was younger than the age threshold: age alone would have called it live
        var next = chain.ContextFor(Harness.T(3, 45), Harness.T(3, 50));
        Assert.True(next.LiveEligible);
        h.Now = Harness.T(3, 52);
        Assert.All(h.Engine.TryIngest(Harness.Bar(3), src, next).Records, x => Assert.Equal(RecordOrigin.ObservedLive, x.Origin));
    }

    [Fact]
    public void A_failed_cycle_or_persistence_outage_breaks_the_chain_and_bars_published_meanwhile_are_recovered()
    {
        var c = new ObservationContinuity(); c.BeginCycle(Harness.T(1));
        Assert.True(c.ContextFor(Harness.T(1, 5), Harness.T(1, 8)).LiveEligible);
        c.Break(RecoveryReason.ServiceOutage);
        c.BeginCycle(Harness.T(1, 40));                                                             // next successful cycle starts a new chain
        var during = c.ContextFor(Harness.T(1, 20), Harness.T(1, 41));
        Assert.False(during.LiveEligible); Assert.Equal(RecoveryReason.ServiceOutage, during.RecoveryReason);
        Assert.True(c.ContextFor(Harness.T(1, 45), Harness.T(1, 46)).LiveEligible);
        c.Break(RecoveryReason.PersistenceOutage); c.BeginCycle(Harness.T(2, 10));
        Assert.Equal(RecoveryReason.PersistenceOutage, c.ContextFor(Harness.T(2), Harness.T(2, 11)).RecoveryReason);
    }

    [Fact]
    public async Task Historical_backfill_and_old_publications_are_never_observed_live_and_age_is_only_a_supplementary_check()
    {
        await using var h = new Harness();
        var src = Synth.Build(8);
        h.Now = Harness.T(60);                                                                      // far later than every bar
        foreach (var r in h.Engine.TryIngest(Harness.Bar(3), src, ObservationContext.Recovery(RecoveryReason.HistoricalBackfill)).Records) Assert.Equal(RecordOrigin.Recovered, r.Origin);
        h.Now = Harness.T(5, 2);
        var aged = h.Engine.TryIngest(Harness.Bar(4), src, new ObservationContext(true, null, Harness.T(1))).Records;     // live chain, but scorable 4 minutes ago
        Assert.All(aged, r => { Assert.Equal(RecordOrigin.Recovered, r.Origin); Assert.Equal(RecoveryReason.AgeOverThreshold, r.RecoveryReason); });
    }

    [Fact]
    public async Task Repeated_recovery_never_creates_a_false_live_record_and_a_correction_keeps_its_root_origin()
    {
        await using var h = new Harness();
        var src = Synth.Build(10);
        for (var i = 1; i <= 6; i++) Ingest(h, src, i, ObservationContext.Recovery(RecoveryReason.StartupReconciliation));
        await h.Writer.FlushAsync();
        var before = h.Journal.ReadAll().Count;
        for (var i = 1; i <= 6; i++) Assert.Empty(Ingest(h, src, i, ObservationContext.Live).Records);   // a "live" re-ingest of a recovered key is a duplicate, not a new live record
        Assert.Equal(before, h.Journal.ReadAll().Count);
        var late = Synth.Build(10, dropContractRow: (b, t) => false, mutateRow: (b, t, row) => b == 5 && t == Synth.Ce(24200) ? row with { EnrichedBuy = row.EnrichedBuy + 500 } : row);
        h.Now = Harness.T(20);
        var corrected = h.Engine.TryIngest(Harness.Bar(5, "v2"), late, ObservationContext.Live).Records;
        Assert.NotEmpty(corrected);
        Assert.All(corrected, r => { Assert.Equal(RecordOrigin.Corrected, r.Origin); Assert.Equal(RecordOrigin.Recovered, r.RootOrigin); Assert.NotNull(r.Supersedes); Assert.True(r.Revision >= 1); });
        await h.Writer.FlushAsync();
        Assert.All(h.Journal.ReadAll().Where(r => r.Revision == 0), r => Assert.Equal(RecordOrigin.Recovered, r.Origin));   // originals untouched
    }
}

public class EventGroupAndSilenceTests
{
    private static BarFacts Bar(int seq, long tick, double endSec, double dur = 30) => new(seq, Harness.T(0).AddSeconds(endSec - dur), Harness.T(0).AddSeconds(endSec), dur, tick, true);

    [Fact]
    public void The_first_bar_of_a_multi_bar_event_is_not_proven_however_long_we_wait_and_is_proven_only_by_a_later_event()
    {
        var b1 = Bar(1, 100, 60); var b2 = Bar(2, 100, 60, dur: 0); var b3 = Bar(3, 101, 95);
        Assert.Empty(EventGroups.Closers([b1]));                                                    // b1 alone, however many seconds pass: nothing in the data proves its event is complete
        Assert.Empty(EventGroups.Closers([b1, b2]));                                                // sibling published later (> any settle delay): still the same event, still unproven
        var closers = EventGroups.Closers([b1, b2, b3]);
        Assert.Equal(3, closers[1]); Assert.Equal(3, closers[2]);                                   // a bar of a strictly later event closes both
        Assert.False(closers.ContainsKey(3));                                                       // the newest bar waits for its own successor
        Assert.Equal(new HashSet<int> { 1, 2 }, WindowChecks.MultiBarEvents([b1, b2, b3]));        // and once both are known they are contaminated, never ordinary bars
    }

    [Fact]
    public async Task A_bar_whose_event_is_unproven_at_the_session_close_is_scored_unavailable_not_as_an_ordinary_bar()
    {
        await using var h = new Harness();
        var src = Synth.Build(30);
        for (var i = 1; i <= 30; i++)
        {
            h.Now = Harness.T(i + 1, 2);
            var bar = Harness.Bar(i); if (i == 30) bar = bar with { Facts = bar.Facts with { GroupProven = false } };
            h.Engine.TryIngest(bar, src, ObservationContext.Live);
        }
        var r30 = h.Engine.Latest(30, 5)!;
        Assert.False(r30.Available); Assert.Contains(Reasons.GroupUnproven, r30.Reasons); Assert.False(r30.SourceEventGroupProven);
        Assert.True(h.Engine.Latest(29, 5)!.Available);                                              // the proven prefix is unaffected
        Assert.True(h.Engine.Latest(30, 5)!.Reasons.Contains(Reasons.GroupUnproven));
    }

    [Fact]
    public async Task Ongoing_futures_silence_is_detected_without_any_new_bar_or_tick_and_clears_when_the_feed_resumes()
    {
        await using var h = new Harness();
        var src = Synth.Build(12);
        h.Feed(0, 11);
        for (var i = 1; i <= 10; i++) h.Ingest(src, i);
        var quiet = Harness.T(11, 7);                                                              // 7 s after the last receipt; no bar closed, no tick arrived since
        Assert.Equal(EngineState.Interrupted, h.Engine.Health(quiet, TimeSpan.FromMinutes(10)).State);
        Assert.Contains("silent", h.Engine.Health(quiet, TimeSpan.FromMinutes(10)).Detail);
        Assert.NotEqual(EngineState.Interrupted, h.Engine.Health(Harness.T(11, 3), TimeSpan.FromMinutes(10)).State);   // 3 s is below the 5 s threshold
        h.Engine.Tracker.Observe(Harness.T(11, 8));                                                // the feed resumes
        Assert.NotEqual(EngineState.Interrupted, h.Engine.Health(Harness.T(11, 9), TimeSpan.FromMinutes(10)).State);
        Assert.NotEmpty(h.Engine.Tracker.Gaps);                                                    // and the pause is now a recorded gap for the bar that spans it
    }
}

public class GreekBaselineTests
{
    private static async Task<Harness> Run(WindowSource src, int bars, Action<Harness>? feed = null)
    {
        var h = new Harness(); feed?.Invoke(h);
        for (var i = 1; i <= bars; i++) h.Ingest(src, i);
        await h.Writer.FlushAsync();
        return h;
    }

    [Fact]
    public async Task A_missing_invalid_or_incomplete_baseline_row_makes_the_greek_metric_and_composite_unavailable_for_exactly_the_windows_that_use_it()
    {
        // baseline of window (end, n) is bar end-n; bar 25's CE24200 row is the baseline of (30,5), (35,10) and (45,20)
        foreach (var variant in new[] { "missing", "delta_end_null", "delta_end_zero" })
        {
            var src = variant == "missing" ? Synth.Build(46, dropContractRow: (b, t) => b == 25 && t == Synth.Ce(24200))
                : Synth.Build(46, mutateRow: (b, t, row) => b == 25 && t == Synth.Ce(24200) ? row with { DeltaEnd = variant == "delta_end_null" ? null : 0d } : row);
            await using var h = await Run(src, 46);
            foreach (var (end, n) in new[] { (30, 5), (35, 10), (45, 20) })
            {
                var r = h.Engine.Latest(end, n)!;
                Assert.False(r.Available, $"{variant} ({end},{n})");
                Assert.Equal("greek_delta_not_valid_for_every_contract", r.Metrics["o_greek"].Unavailable);
                Assert.Null(r.Composite); Assert.Null(r.Options);                                    // strict complete case: never a partial or zero Greek
            }
            Assert.True(h.Engine.Latest(31, 5)!.Available); Assert.True(h.Engine.Latest(46, 20)!.Available);     // neighbouring windows use other baselines
        }
    }

    [Fact]
    public async Task A_baseline_row_that_arrives_late_revises_exactly_the_dependent_windows_up_to_twenty_bars_ahead()
    {
        var bad = Synth.Build(46, dropContractRow: (b, t) => b == 25 && t == Synth.Ce(24200));
        var good = Synth.Build(46);
        await using var h = await Run(bad, 46);
        Assert.False(h.Engine.Latest(45, 20)!.Available);
        h.Now = Harness.T(60);
        h.Engine.Ingest(Harness.Bar(25, "v2"), good);                                                // the sidecar row for bar 25 arrives late
        await h.Writer.FlushAsync();
        foreach (var (end, n) in new[] { (30, 5), (35, 10), (45, 20) }) { var r = h.Engine.Latest(end, n)!; Assert.True(r.Available, $"({end},{n})"); Assert.True(r.Revision >= 1); Assert.Equal(RecordOrigin.Corrected, r.Origin); }
        Assert.Equal(0, h.Engine.Latest(31, 5)!.Revision);                                           // unrelated window untouched
        Assert.Equal(0, h.Engine.Latest(46, 20)!.Revision);
        Assert.Equal(25 + MarketStateEngine.DependencyBars, 45);                                    // the farthest dependent end of bar b is b + 20
    }

    [Fact]
    public async Task A_receipt_gap_in_the_baseline_bar_alone_does_not_remove_a_clean_window_this_is_the_research_mask_behaviour()
    {
        var src = Synth.Build(32);
        await using var h = await Run(src, 32, hh => { hh.FeedSeconds(0, 25 * 60 + 10); hh.FeedSeconds(25 * 60 + 22, 40 * 60); });   // a 12 s pause inside bar 25
        Assert.Contains(Reasons.GapOverlap, h.Engine.Latest(25, 5)!.Reasons);
        Assert.Contains(Reasons.GapOverlap, h.Engine.Latest(29, 5)!.Reasons);                         // window 25..29 contains the gap bar
        var w = h.Engine.Latest(30, 5)!;                                                              // window 26..30: baseline is bar 25, which is outside the window
        Assert.True(w.Available);                                                                     // documented, mask-consistent: not changed without a materially established defect
    }
}
