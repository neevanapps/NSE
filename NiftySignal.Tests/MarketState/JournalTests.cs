using System.Text;
using NiftySignal.MarketState;
using Xunit;

namespace NiftySignal.Tests.MarketState;

public class JournalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ms-journal-" + Guid.NewGuid().ToString("N"));
    private static readonly DateOnly Day = new(2026, 12, 1);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static ShadowRecord Rec(int bar, int window = 5, int rev = 0, double? composite = 1.5, string status = RecordStatus.Available) =>
        new(ShadowRecord.IdFor("2026-12-01", bar, window, rev), 2, "2026-12-01", bar, window, rev, RecordOrigin.ObservedLive, status, null, null, 24200, "market-state-calibration-17dev-v2", "abc", Methodology.Id, "b", 7, "DTE2+", "2026-12-08",
            Methodology.Metrics.ToDictionary(m => m, m => new MetricCell(null, null, null, null, null, null, Methodology.Weight(m), null, null)), null, null, composite, null, null, null, [], 0, "h" + bar);

    private static SessionMeta Meta(string sha = "abc", string id = "market-state-calibration-17dev-v2", string meth = "market-state-composite-9m-v1") =>
        new(1, "2026-12-01", id, sha, "file", meth, "b", 7, "DTE2+", "2026-12-08", DateTimeOffset.UnixEpoch);

    [Fact]
    public void Records_round_trip_and_unavailable_values_are_explicit_nulls_never_zero()
    {
        var j = new ShadowJournal(_root, Day);
        j.Append(Rec(1, composite: null, status: RecordStatus.Unavailable));
        var line = File.ReadAllText(j.ScoresPath);
        Assert.Contains("\"composite\":null", line); Assert.DoesNotContain("\"composite\":0", line); Assert.Contains("\"pressure\":null", line);
        var back = j.ReadAll().Single();
        Assert.Null(back.Composite); Assert.Equal(RecordStatus.Unavailable, back.Status); Assert.Equal(9, back.Metrics.Count);
    }

    [Fact]
    public void A_torn_final_record_is_ignored_by_readers_and_trimmed_before_the_next_append()
    {
        var j = new ShadowJournal(_root, Day);
        j.Append(Rec(1)); j.Append(Rec(2));
        File.AppendAllText(j.ScoresPath, "{\"recordId\":\"2026-12-01:3:5:r0\",\"sess", new UTF8Encoding(false));    // crash mid-write: no newline
        var all = j.ReadAll(out var skipped);
        Assert.Equal(2, all.Count); Assert.Equal(1, skipped);
        j.Append(Rec(3));
        var after = j.ReadAll(out var skipped2);
        Assert.Equal(new[] { 1, 2, 3 }, after.Select(r => r.BarSeq)); Assert.Equal(0, skipped2);
        Assert.All(File.ReadAllLines(j.ScoresPath), l => Assert.StartsWith("{", l));
    }

    [Fact]
    public void A_torn_file_with_no_complete_line_is_emptied_not_misread()
    {
        var j = new ShadowJournal(_root, Day);
        Directory.CreateDirectory(j.Directory);
        File.WriteAllText(j.ScoresPath, "{\"half");
        Assert.Empty(j.ReadAll());
        j.Append(Rec(1));
        Assert.Single(j.ReadAll());
    }

    [Fact]
    public void Latest_picks_the_newest_revision_and_the_original_line_survives()
    {
        var j = new ShadowJournal(_root, Day);
        j.Append(Rec(5, rev: 0, composite: 1)); j.Append(Rec(5, rev: 1, composite: 2)); j.Append(Rec(6));
        var all = j.ReadAll();
        Assert.Equal(3, all.Count);
        var latest = ShadowJournal.Latest(all);
        Assert.Equal(2, latest[(5, 5)].Composite); Assert.Equal(1, latest[(5, 5)].Revision);
        Assert.Contains(all, r => r.Revision == 0 && r.Composite == 1);
    }

    [Fact]
    public void Session_pin_is_created_once_survives_restart_and_refuses_a_mid_session_change()
    {
        var j = new ShadowJournal(_root, Day);
        j.Pin(Meta());
        var restarted = new ShadowJournal(_root, Day);
        Assert.Equal("abc", restarted.Pin(Meta()).ArtifactBodySha256);                                       // same artifact: accepted
        Assert.Throws<PinMismatchException>(() => restarted.Pin(Meta(sha: "def")));                             // different hash
        Assert.Throws<PinMismatchException>(() => restarted.Pin(Meta(id: "market-state-calibration-17dev-v1")));  // different artifact
        Assert.Throws<PinMismatchException>(() => restarted.Pin(Meta(meth: "market-state-composite-8m-v1")));    // different methodology
        Assert.Equal("abc", JsonPin().ArtifactBodySha256);                                                     // the file was never overwritten

        SessionMeta JsonPin() => System.Text.Json.JsonSerializer.Deserialize<SessionMeta>(File.ReadAllText(j.MetaPath), ShadowRecord.Json)!;
    }

    [Fact]
    public async Task Writer_persists_asynchronously_and_reports_health()
    {
        var j = new ShadowJournal(_root, Day);
        await using var w = new ShadowWriter(j);
        for (var i = 1; i <= 50; i++) Assert.True(w.TryEnqueue(Rec(i)) > 0);
        await w.FlushAsync();
        Assert.Equal(50, j.ReadAll().Count);
        Assert.Equal(PersistenceState.Healthy, w.Health.State); Assert.Equal(50, w.Health.Written); Assert.Equal(0, w.Health.Rejected); Assert.Equal(50, w.Health.DurableSeq);
    }

    [Fact]
    public async Task A_full_queue_never_blocks_or_throws_and_refusals_are_counted()
    {
        var j = new ShadowJournal(_root, Day);
        var gate = new TaskCompletionSource();
        await using var w = new ShadowWriter(j, capacity: 4) { WriteOverride = async (r, jj) => { await gate.Task; jj.Append(r); } };
        var accepted = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 1; i <= 100; i++) if (w.TryEnqueue(Rec(i)) > 0) accepted++;
        Assert.True(sw.ElapsedMilliseconds < 1000);                                                              // non-blocking
        Assert.InRange(accepted, 4, 6);
        Assert.Equal(100 - accepted, w.Health.Rejected); Assert.Equal(PersistenceState.Degraded, w.Health.State);
        gate.SetResult();
        await w.FlushAsync();
        Assert.Equal(accepted, j.ReadAll().Count);
    }

    [Fact]
    public async Task Write_failure_is_contained_reported_and_retried_until_it_recovers()
    {
        var j = new ShadowJournal(_root, Day);
        var fail = true;
        await using var w = new ShadowWriter(j, retry: TimeSpan.FromMilliseconds(10)) { WriteOverride = (r, jj) => fail ? throw new IOException("disk full") : Task.Run(() => jj.Append(r)) };
        Assert.True(w.TryEnqueue(Rec(1)) > 0);                                                                     // the caller never sees the failure
        await Task.Delay(150);
        Assert.Equal(PersistenceState.Failed, w.Health.State); Assert.Contains("disk full", w.Health.LastError);
        fail = false;
        await w.FlushAsync(TimeSpan.FromSeconds(5));
        Assert.Single(j.ReadAll()); Assert.Equal(1, w.Health.Written);
    }

    [Fact]
    public void Export_read_path_returns_every_line_as_standalone_json()
    {
        var j = new ShadowJournal(_root, Day);
        j.Append(Rec(1)); j.Append(Rec(2));
        foreach (var l in File.ReadAllLines(j.ScoresPath)) { using var d = System.Text.Json.JsonDocument.Parse(l); Assert.Equal("market-state-calibration-17dev-v2", d.RootElement.GetProperty("artifactId").GetString()); }
    }
}

public class IsolationTests
{
    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "NiftySignal.slnx"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    /// <summary>The shadow service is observed by the Dashboard and tested; no Host, Observer, Execution, trading or paper-engine project may reference it (no execution dependency).</summary>
    [Fact]
    public void Only_the_dashboard_and_tests_reference_the_market_state_project_and_it_references_nothing_but_the_calculators()
    {
        var root = RepoRoot();
        var referencing = Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar))
            .Where(f => File.ReadAllText(f).Contains("NiftySignal.MarketState", StringComparison.Ordinal) && !f.EndsWith("NiftySignal.MarketState.csproj", StringComparison.Ordinal))
            .Select(f => Path.GetFileNameWithoutExtension(f)).OrderBy(x => x).ToList();
        Assert.Equal(new[] { "NiftySignal.Dashboard", "NiftySignal.Tests" }, referencing);
        var own = File.ReadAllText(Path.Combine(root, "NiftySignal.MarketState", "NiftySignal.MarketState.csproj"));
        var refs = System.Text.RegularExpressions.Regex.Matches(own, "ProjectReference Include=\"([^\"]+)\"").Select(m => m.Groups[1].Value).ToList();
        Assert.Single(refs); Assert.Contains("NiftySignal.MarketSummary", refs[0]);
    }

    [Fact]
    public void Market_state_sources_contain_no_database_or_execution_types()
    {
        var root = RepoRoot();
        foreach (var f in Directory.EnumerateFiles(Path.Combine(root, "NiftySignal.MarketState"), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains("obj") && !f.Contains("bin")))
        {
            var t = File.ReadAllText(f);
            Assert.DoesNotContain("EntityFramework", t); Assert.DoesNotContain("Npgsql", t); Assert.DoesNotContain("NiftySignal.Execution", t); Assert.DoesNotContain("NiftySignal.Trading", t); Assert.DoesNotContain("PaperEngineV2", t);
        }
    }
}
