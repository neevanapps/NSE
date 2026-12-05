using System.Diagnostics;
using System.Text.Json;
using NiftySignal.MarketState;
using Xunit;
using Xunit.Abstractions;

namespace NiftySignal.Tests.MarketState;

/// <summary>
/// Evidence generators for the implementation report. They only write files / print numbers when MARKET_STATE_EVIDENCE_DIR is set, so a normal run is a cheap no-op check that the scenarios still execute.
/// Everything here is SYNTHETIC (Synth); none of it is market data.
/// </summary>
public class EvidenceTests(ITestOutputHelper output)
{
    private static string? Dir => Environment.GetEnvironmentVariable("MARKET_STATE_EVIDENCE_DIR");

    [Fact]
    public async Task Sample_persisted_records_unavailable_recovered_and_corrected()
    {
        await using var h = new Harness();
        var early = Synth.Build(60, dropContractRow: (bar, tok) => bar == 25 && tok == Synth.Ce(24200));
        var full = Synth.Build(60);
        h.Feed(0, 61);
        h.Engine.Tracker.Observe(Harness.T(40).AddSeconds(12)); // an extra later pause: bars around minute 40..41
        for (var i = 1; i <= 60; i++) h.Ingest(early, i);
        h.Engine.Ingest(Harness.Bar(25, "late-row"), full);                      // corrected: the original line stays
        await h.Writer.FlushAsync();
        var all = h.Journal.ReadAll();
        var unavailable = all.First(r => r.Status == RecordStatus.Unavailable && r.Revision == 0 && r.WindowBars == 5);
        var original = all.First(r => r.BarSeq == 25 && r.WindowBars == 5 && r.Revision == 0);
        var corrected = all.First(r => r.BarSeq == 25 && r.WindowBars == 5 && r.Revision == 1);
        // recovered: a new process that sees a bar published long ago
        await using var w2 = new ShadowWriter(new ShadowJournal(h.Root, Harness.Day));
        var e2 = new MarketStateEngine(h.Artifact, w2, Harness.Day, DteInfo.From(Harness.Day, Synth.Expiry), "test-build-restart", () => Harness.T(200));
        e2.Restore(h.Journal.ReadAll());
        var src61 = Synth.Build(61);
        var recovered = e2.Ingest(Harness.Bar(61), src61).First(r => r.WindowBars == 5);
        Assert.Equal(RecordOrigin.Recovered, recovered.Origin); Assert.Equal(RecordOrigin.Corrected, corrected.Origin); Assert.Equal(RecordStatus.Unavailable, unavailable.Status);
        Assert.NotEqual(original.ContentHash, corrected.ContentHash);
        if (Dir is null) return;
        Directory.CreateDirectory(Dir);
        var opt = new JsonSerializerOptions(ShadowRecord.Json) { WriteIndented = true };
        File.WriteAllText(Path.Combine(Dir, "sample_unavailable_record.json"), JsonSerializer.Serialize(unavailable, opt));
        File.WriteAllText(Path.Combine(Dir, "sample_original_before_correction.json"), JsonSerializer.Serialize(original, opt));
        File.WriteAllText(Path.Combine(Dir, "sample_corrected_revision.json"), JsonSerializer.Serialize(corrected, opt));
        File.WriteAllText(Path.Combine(Dir, "sample_recovered_record.json"), JsonSerializer.Serialize(recovered, opt));
        File.WriteAllText(Path.Combine(Dir, "sample_available_record.json"), JsonSerializer.Serialize(all.Last(r => r.Available && r.WindowBars == 20 && r.Revision == 0), opt));
        var id = h.Artifact.Identity;
        h.Journal.Pin(new SessionMeta(1, "2026-12-01", id.ArtifactId, id.BodySha256, id.FileSha256, id.MethodologyId, "test-build", 7, "DTE2+", "2026-12-08", new DateTimeOffset(2026, 12, 1, 3, 45, 0, TimeSpan.Zero)));
        File.Copy(h.Journal.MetaPath, Path.Combine(Dir, "sample_session_meta.json"), true);
    }

    private static double Pct(List<double> sorted, double p) => sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(p * sorted.Count) - 1)];

    [Fact]
    public async Task Engine_and_journal_cost_per_bar()
    {
        await using var h = new Harness();
        var src = Synth.Build(400);
        var engineMs = new List<double>(); var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var proc = Process.GetCurrentProcess(); var cpu0 = proc.TotalProcessorTime; var mem0 = GC.GetTotalMemory(true);
        var wall = Stopwatch.StartNew();
        for (var i = 1; i <= 400; i++)
        {
            var sw = Stopwatch.StartNew(); h.Ingest(src, i); sw.Stop(); engineMs.Add(sw.Elapsed.TotalMilliseconds);
        }
        wall.Stop(); await h.Writer.FlushAsync(TimeSpan.FromSeconds(30));
        proc.Refresh(); var cpu = (proc.TotalProcessorTime - cpu0).TotalMilliseconds; var mem1 = GC.GetTotalMemory(false);
        var sorted = engineMs.OrderBy(x => x).ToList();
        var records = h.Journal.ReadAll().Count;
        var fileBytes = new FileInfo(h.Journal.ScoresPath).Length;
        var summary = $"bars=400 windows=3 records={records} file_bytes={fileBytes} bytes_per_record={fileBytes / Math.Max(1, records)} " +
            $"ingest_ms p50={Pct(sorted, .5):0.00} p95={Pct(sorted, .95):0.00} p99={Pct(sorted, .99):0.00} max={sorted[^1]:0.00} " +
            $"wall_s={wall.Elapsed.TotalSeconds:0.00} cpu_ms_total={cpu:0} alloc_MB={(GC.GetAllocatedBytesForCurrentThread() - allocBefore) / 1e6:0.0} heap_delta_MB={(mem1 - mem0) / 1e6:0.0} writer={h.Writer.Health.State} written={h.Writer.Health.Written} rejected={h.Writer.Health.Rejected}";
        output.WriteLine(summary);
        Assert.Equal(1200, records); Assert.Equal(0, h.Writer.Health.Rejected);
        Assert.True(Pct(sorted, .99) < 1000, summary);                      // one bar is ~tens of seconds; the engine must be orders of magnitude below that
        if (Dir is not null) { Directory.CreateDirectory(Dir); File.WriteAllText(Path.Combine(Dir, "performance_engine.txt"), summary + Environment.NewLine); }
    }

    [Fact]
    public async Task Durable_append_latency_and_queue_behaviour()
    {
        var root = Path.Combine(Path.GetTempPath(), "ms-perf-" + Guid.NewGuid().ToString("N"));
        try
        {
            var j = new ShadowJournal(root, Harness.Day);
            await using var h = new Harness();
            var src = Synth.Build(30);
            for (var i = 1; i <= 30; i++) h.Ingest(src, i);
            var sample = h.Engine.Snapshot().First(r => r.Available);
            var ms = new List<double>();
            for (var i = 0; i < 300; i++) { var sw = Stopwatch.StartNew(); j.Append(sample with { RecordId = "x" + i }); sw.Stop(); ms.Add(sw.Elapsed.TotalMilliseconds); }
            var s = ms.OrderBy(x => x).ToList();
            var summary = $"durable_append(flush to disk) n=300 p50={Pct(s, .5):0.00}ms p95={Pct(s, .95):0.00}ms p99={Pct(s, .99):0.00}ms max={s[^1]:0.00}ms (done on the writer thread, never on the bar path)";
            output.WriteLine(summary);
            if (Dir is not null) { Directory.CreateDirectory(Dir); File.WriteAllText(Path.Combine(Dir, "performance_journal.txt"), summary + Environment.NewLine); }
            Assert.True(s[^1] < 5000);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
