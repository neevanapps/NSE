using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Services;
using NiftySignal.Dashboard.Services.MarketState;
using NiftySignal.Domain.Entities;
using NiftySignal.Domain.Enums;
using NiftySignal.Domain.ValueObjects;
using NiftySignal.Host;
using NiftySignal.Persistence;
using NiftySignal.Pricing;
using NiftySignal.MarketState;
using NiftySignal.Tests.AdaptiveObserver;
using Xunit;

namespace NiftySignal.Tests.MarketState;

/// <summary>
/// DB-backed performance and reliability measurement of the Market State service against a SCRATCH PostgreSQL (loopback, maintenance db postgres, from NSE_ADAPTIVE_MIGRATION_TEST_DB; two disposable databases are created and dropped).
/// The Observer schema is the real migrations; the session, ticks and every sidecar row are written by the Observer's own recovery and publication code from synthetic ticks, so the SQL the Dashboard sees is the production SQL.
/// Skipped unless <c>NSE_ADAPTIVE_MIGRATION_TEST_DB</c> AND <c>MARKET_STATE_PERF_OUT</c> are set. The server needs pg_stat_statements in shared_preload_libraries for the query counters.
/// Limits (stated in the report): no depth-5 rows, synthetic 130-volume bars (not 13,650), a ±7-strike ladder, a scratch cluster on the same machine; figures are indicative, not a production forecast.
/// </summary>
public sealed class MarketStatePerfDbTests
{
    private sealed class PerfFactAttribute : FactAttribute
    {
        public PerfFactAttribute()
        {
            if (!AdaptivePg.Available || Environment.GetEnvironmentVariable("MARKET_STATE_PERF_OUT") is not { Length: > 0 })
                Skip = "NSE_ADAPTIVE_MIGRATION_TEST_DB and MARKET_STATE_PERF_OUT are not both set: the DB-backed Market State performance run is skipped.";
        }
    }

    private sealed class ObsFactory(DbContextOptions<AdaptiveObserverDbContext> o) : IDbContextFactory<AdaptiveObserverDbContext> { public AdaptiveObserverDbContext CreateDbContext() => new(o); }
    private sealed class TickFactory(DbContextOptions<NiftySignalDbContext> o) : IDbContextFactory<NiftySignalDbContext> { public NiftySignalDbContext CreateDbContext() => new(o); }
    private sealed class ShiftedClock(TimeSpan shift) : TimeProvider { public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow - shift; }

    private sealed record Q(string Query, long Calls, double TotalMs, double MeanMs, long Rows, long Hit, long Read);

    private static async Task<List<Q>> StatsAsync(string cs, string dbName)
    {
        var list = new List<Q>();
        await using var c = new NpgsqlConnection(cs); await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(@"select query, calls, total_exec_time, mean_exec_time, rows, shared_blks_hit, shared_blks_read from pg_stat_statements s join pg_database d on d.oid=s.dbid
            where d.datname=@d and query not ilike '%pg_stat_statements%' and query not ilike '%pg_database%' and query not ilike 'SET %' and query not ilike 'CREATE%' and query not ilike 'DROP%' and query not ilike 'DEALLOCATE%' and (query ilike '%adaptive_%' or query ilike '%ticks%')
            order by total_exec_time desc", c);
        cmd.Parameters.AddWithValue("d", dbName);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(new Q(r.GetString(0), r.GetInt64(1), r.GetDouble(2), r.GetDouble(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6)));
        return list;
    }

    private static async Task ResetStatsAsync(string cs) { await using var c = new NpgsqlConnection(cs); await c.OpenAsync(); await using var cmd = new NpgsqlCommand("select pg_stat_statements_reset()", c); await cmd.ExecuteScalarAsync(); }

    private static string Table(IReadOnlyList<Q> qs, int top = 12)
    {
        var sb = new StringBuilder();
        sb.AppendLine("| calls | total ms | mean ms | rows | blks hit | blks read | statement |"); sb.AppendLine("|---:|---:|---:|---:|---:|---:|---|");
        foreach (var q in qs.Take(top)) sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| {q.Calls} | {q.TotalMs:F1} | {q.MeanMs:F3} | {q.Rows} | {q.Hit} | {q.Read} | `{Short(q.Query)}` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| **{qs.Sum(x => x.Calls)}** | **{qs.Sum(x => x.TotalMs):F1}** | | {qs.Sum(x => x.Rows)} | {qs.Sum(x => x.Hit)} | {qs.Sum(x => x.Read)} | **all statements ({qs.Count} distinct)** |"));
        return sb.ToString();
    }

    private static string Short(string q) { q = string.Join(' ', q.Split(['\r', '\n', ' '], StringSplitOptions.RemoveEmptyEntries)); return q.Length > 150 ? q[..150] + "…" : q; }

    private static double Pct(List<double> v, double p) { if (v.Count == 0) return double.NaN; v = [.. v.OrderBy(x => x)]; return v[(int)Math.Min(v.Count - 1, Math.Floor(p * v.Count))]; }

    [PerfFact]
    public async Task Database_backed_performance_and_recovery()
    {
        var outDir = Environment.GetEnvironmentVariable("MARKET_STATE_PERF_OUT")!; Directory.CreateDirectory(outDir);
        await using var obsDb = await TempAdaptiveDatabase.CreateAsync("ms_perf_obs_");
        await using var tickDbTemp = await TempAdaptiveDatabase.CreateAsync("ms_perf_tick_");
        await obsDb.MigrateAsync();
        await obsDb.ExecAsync("create extension if not exists pg_stat_statements");
        var obsOptions = new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseNpgsql(obsDb.ConnectionString.Replace("Pooling=False", "Pooling=True")).Options;
        var tickOptions = new DbContextOptionsBuilder<NiftySignalDbContext>().UseNpgsql(tickDbTemp.ConnectionString.Replace("Pooling=False", "Pooling=True")).Options;
        await using (var t = new NiftySignalDbContext(tickOptions)) await t.Database.EnsureCreatedAsync();

        // The service clock is shifted back so the real time of day (after the 15:30 close) cannot trigger the session-closed path: the run models 10:00 IST of today.
        var shift = TimeSpan.FromTicks(Math.Max(0, (DateTimeOffset.UtcNow - new DateTimeOffset(DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).DateTime).ToDateTime(new TimeOnly(10, 0)), TimeSpan.FromHours(5.5))).Ticks));
        if (shift == TimeSpan.Zero) shift = TimeSpan.Zero;
        var clock = new ShiftedClock(shift);
        var day = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5.5)).DateTime);
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(4, 0)), TimeSpan.Zero);          // 09:30 IST
        var expiry = day.AddDays(4);
        var chain = Enumerable.Range(0, 15).SelectMany(k => new[] { OptionType.Call, OptionType.Put }
            .Select(side => new ObserverOptionInstrument($"S-{(side == OptionType.Call ? "C" : "P")}{k}", $"SYN{22650 + 50 * k}{(side == OptionType.Call ? "CE" : "PE")}", side, 22650 + 50 * k, expiry, 65))).ToList();
        const int Seconds = 900;

        await using var source = new NiftySignalDbContext(tickOptions);
        source.Instruments.Add(new Instrument { Token = "S-SPOT", Exchange = Exchange.Nse, TradingSymbol = "Nifty 50", InstrumentType = InstrumentType.Index, Underlying = "NIFTY", AsOfDate = day });
        var random = new Random(5); var volume = new Dictionary<string, long>();
        for (var second = 0; second < Seconds; second++)
        {
            var spot = 22960 + second * 0.05 + random.Next(-4, 5);
            void Add(string token, decimal price, long traded, bool depth)
            {
                volume[token] = volume.GetValueOrDefault(token, 1000) + traded; long Q() => 10 + random.Next(200);
                source.Ticks.Add(new Tick { Token = token, Exchange = depth ? Exchange.Nfo : Exchange.Nse, ExchangeTimestamp = at.AddSeconds(second), ReceivedAt = at.AddSeconds(second).AddMilliseconds(random.Next(0, 900)), LastPrice = price, Volume = volume[token], OpenInterest = 100000 + random.Next(500),
                    Depth = depth ? new MarketDepth(price - .5m, Q(), price - .55m, Q(), price - .6m, Q(), price - .65m, Q(), price - .7m, Q(), price + .5m, Q(), price + .55m, Q(), price + .6m, Q(), price + .65m, Q(), price + .7m, Q()) : null });
            }
            Add("S-SPOT", (decimal)spot, 0, false);
            foreach (var option in chain)
            {
                var model = AdaptiveResearchPricing.Price(option.OptionType, spot + 10, option.Strike, TimeToExpiry.YearsUntilExpiry(expiry, at.AddSeconds(second)), .065, .18);
                Add(option.Token, Math.Max(1m, Math.Round((decimal)model * 20) / 20 + random.Next(-2, 3) * .05m), random.Next(0, 40), true);
            }
            Add("S-FUT", Math.Round((decimal)spot + 10 + random.Next(-3, 4)), random.Next(0, 60), true);
        }
        await source.SaveChangesAsync(); source.ChangeTracker.Clear();

        long sessionId; AdaptiveObserverSessionContext context;
        await using (var db = new AdaptiveObserverDbContext(obsOptions))
        {
            var row = new AdaptiveSessionStateRow
            {
                TradeDate = day, ModelVersion = AdaptiveFixedClockV1.ModelVersion, AtmRuleVersion = AtmCenterRules.SpotV1Version, SourceBranch = "market-state-perf", SourceCommitSha = "perf", BuildUtc = at,
                FutureToken = "S-FUT", FutureSymbol = "NIFTYFUT", FutureExpiry = expiry, WeeklyOptionExpiry = expiry, LotSize = 65, RiskFreeRate = .065, OptionUniverseJson = JsonSerializer.Serialize(chain),
                OpeningWindowStartUtc = at.AddMinutes(-15), OpeningWindowEndUtc = at, EstimatorName = "synthetic", CreatedAtUtc = at, BaseBarVolume = 130, RollingWindowBars = 10, RollingWindowVolume = 1300, StrongThreshold = .2,
            };
            db.Sessions.Add(row); await db.SaveChangesAsync();
            db.Runtime.Add(new AdaptiveObserverRuntimeRow { SessionId = row.Id, LastHeartbeatUtc = at }); await db.SaveChangesAsync();
            sessionId = row.Id;
            var definition = new AdaptiveSessionDefinition(day, row.FutureToken, row.FutureSymbol, expiry, 65, 130);
            context = new AdaptiveObserverSessionContext(row, definition, expiry, chain, null, at);
        }
        var persistence = new AdaptiveObserverPersistence(NullLogger<AdaptiveObserverPersistence>.Instance);
        var supplemental = new AdaptiveSupplementalPersistence(NullLogger<AdaptiveSupplementalPersistence>.Instance);
        var recovery = new AdaptiveStateRecoveryService(new AdaptiveSourceTickReader(), persistence, new AdaptiveWeak2ObservationService(NullLogger<AdaptiveWeak2ObservationService>.Instance),
            NullLogger<AdaptiveStateRecoveryService>.Instance, supplemental, new AdaptiveSessionSupplementalService(NullLogger<AdaptiveSessionSupplementalService>.Instance));

        // Advances the synthetic Observer to `seconds` into the session: its own recovery writes bars, strike rows and futures sidecars; its own publisher writes the publication rows.
        async Task<int> AdvanceAsync(int seconds)
        {
            await using var db = new AdaptiveObserverDbContext(obsOptions);
            await using var src = new NiftySignalDbContext(tickOptions);
            var result = await recovery.RecoverAsync(src, db, context, at.AddSeconds(seconds), default);
            var last = result.Engine.FutureBars.Count(x => x.IsComplete);
            await AdaptiveBarPublisher.PublishMissingAsync(db, sessionId, null, clock.GetUtcNow(), default);
            var rt = await db.Runtime.SingleAsync(x => x.SessionId == sessionId);
            rt.RuntimeStatus = AdaptiveRuntimeStatus.Live; rt.LastCompletedBarSeq = last; rt.LastHeartbeatUtc = DateTimeOffset.UtcNow; rt.LastError = null; rt.RecoveryPhase = null;
            await db.SaveChangesAsync();
            return last;
        }

        var report = new StringBuilder();
        var plans = new StringBuilder();
        void H(string s) { report.AppendLine(); report.AppendLine("## " + s); report.AppendLine(); }
        void P(string s) => report.AppendLine(s);
        string dbName = obsDb.Name;
        void Flush() => File.WriteAllText(Path.Combine(outDir, "db_perf_report.md"), "# Market State V1 — DB-backed performance (scratch PostgreSQL)" + Environment.NewLine + report);
        string Diag(MarketStateStore st) { var v = st.View; return $"[diag] mode={v.Mode} state={v.Health?.State} message=\"{v.Message}\" records={v.Records.Count} maxBar={v.Records.Select(r => r.BarSeq).DefaultIfEmpty(0).Max()} persistence={v.Persistence?.State}/{v.Persistence?.LastError}"; }

        var initialBars = await AdvanceAsync(300);
        Assert.True(initialBars >= 20, $"the synthetic session produced only {initialBars} bars");
        P($"Scratch cluster: PostgreSQL via NSE_ADAPTIVE_MIGRATION_TEST_DB (loopback). Observer database `{dbName}` migrated with the real migrations; Ticks database created with EnsureCreated (model indexes, no Timescale). Session {sessionId} of {day:yyyy-MM-dd}, {initialBars} completed bars after the first 300 s, 15 strikes x CE/PE, 130-volume bars, no depth-5 rows.");
        P($"Service clock shifted by {shift.TotalHours:F2} h (models 10:00 IST) so the run is independent of the real time of day.");

        // ---- baseline: the existing Dashboard read the Home page performs, measured the same way ----
        var data = new AdaptiveObserverDataService(new ObsFactory(obsOptions), NullLogger<AdaptiveObserverDataService>.Instance);
        await ResetStatsAsync(obsDb.ConnectionString);
        var baseLat = new List<double>();
        for (var i = 0; i < 20; i++) { var sw = Stopwatch.StartNew(); await data.LoadSnapshotAsync(10); baseLat.Add(sw.Elapsed.TotalMilliseconds); }
        var baseStats = await StatsAsync(obsDb.ConnectionString, dbName);
        H("0. Baseline (feature disabled / existing Dashboard read)");
        P("With `MarketState:Enabled=false` the service issues **0 queries** (it returns before touching a database; unit-tested). For scale, the existing Home page snapshot read (`LoadSnapshotAsync(10)`), 20 calls:");
        P(string.Create(CultureInfo.InvariantCulture, $"latency p50 {Pct(baseLat, .5):F1} ms, p95 {Pct(baseLat, .95):F1} ms; {baseStats.Sum(x => x.Calls)} statements ({baseStats.Sum(x => x.Calls) / 20.0:F1} per call), {baseStats.Sum(x => x.TotalMs):F0} ms total DB time."));

        var opts = new MarketStateOptions { Enabled = true, JournalRoot = Path.Combine(outDir, "perf-journal"), ArtifactPath = Fx.ArtifactV2Path, PollSeconds = 1, RecheckSeconds = 20, DurableWaitSeconds = 3 };
        if (Directory.Exists(opts.JournalRoot)) Directory.Delete(opts.JournalRoot, true);
        var store = new MarketStateStore();
        var service = new MarketStateService(data, new TickFactory(tickOptions), Options.Create(opts), store, NullLogger<MarketStateService>.Instance, clock);
        var proc = Process.GetCurrentProcess();

        // ---- phase 1: start / backfill / reconciliation ----
        await ResetStatsAsync(obsDb.ConnectionString);
        proc.Refresh(); var cpu0 = proc.TotalProcessorTime; var mem0 = GC.GetTotalMemory(true);
        var swStart = Stopwatch.StartNew();
        await service.StartAsync(default);
        while (swStart.Elapsed < TimeSpan.FromSeconds(40) && (store.View.Records.Count < (initialBars - 1) * 3 || store.View.Mode != MarketStateMode.Running)) await Task.Delay(50);
        var backfillMs = swStart.Elapsed.TotalMilliseconds;
        await Task.Delay(1500);
        var backfillStats = await StatsAsync(obsDb.ConnectionString, dbName);
        proc.Refresh(); var cpuBackfill = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
        H("1. Start-up reconciliation / backfill");
        P(string.Create(CultureInfo.InvariantCulture, $"{initialBars} bars published before the start; first full view with {store.View.Records.Count} records ({store.View.Records.Count(r => r.Origin == RecordOrigin.Recovered)} recovered, {store.View.Records.Count(r => r.Origin == RecordOrigin.ObservedLive)} observed_live) after **{backfillMs:F0} ms**; process CPU {cpuBackfill:F0} ms; managed heap delta {(GC.GetTotalMemory(false) - mem0) / 1048576.0:F1} MB."));
        P("Statements (pg_stat_statements, this phase only, after 1.5 s of further polling):"); P(""); P(Table(backfillStats));
        P(Diag(store)); Flush();
        Assert.DoesNotContain("cycle failed", store.View.Message ?? "");                    // regression: a +05:30 DateTimeOffset query parameter made every cycle fail against a real PostgreSQL
        Assert.True(store.View.Records.Count > 0, "the service produced no records from the database");
        var snapshotAfterBackfill = store.View;

        // ---- phase 2: idle polling ----
        await ResetStatsAsync(obsDb.ConnectionString);
        proc.Refresh(); var cpuIdle0 = proc.TotalProcessorTime; var idleSw = Stopwatch.StartNew();
        await Task.Delay(TimeSpan.FromSeconds(30));
        proc.Refresh(); var cpuIdle = (proc.TotalProcessorTime - cpuIdle0).TotalMilliseconds; var idleStats = await StatsAsync(obsDb.ConnectionString, dbName);
        H("2. Idle polling (no new bar), 30 s at PollSeconds=1");
        P(string.Create(CultureInfo.InvariantCulture, $"{idleStats.Sum(x => x.Calls)} statements in {idleSw.Elapsed.TotalSeconds:F0} s = {idleStats.Sum(x => x.Calls) / idleSw.Elapsed.TotalSeconds:F1}/s; DB execution time {idleStats.Sum(x => x.TotalMs):F0} ms total ({idleStats.Sum(x => x.TotalMs) / idleSw.Elapsed.TotalSeconds:F2} ms/s); process CPU {cpuIdle:F0} ms ({cpuIdle / idleSw.Elapsed.TotalMilliseconds * 100:F2}% of one core). Includes one 20 s recheck that re-reads the last {opts.RecheckBars} bars."));
        P(""); P(Table(idleStats));

        // ---- phase 3: live bars, publication-to-visible latency ----
        await ResetStatsAsync(obsDb.ConnectionString);
        var latencies = new List<double>(); var ackLat = new List<double>(); var perBarStats = new List<string>();
        var seen = snapshotAfterBackfill.Records.Select(r => r.BarSeq).DefaultIfEmpty(0).Max();
        var published = initialBars;
        var liveSw = Stopwatch.StartNew(); var viewReads = new List<double>();
        for (var sec = 305; sec <= Seconds && latencies.Count < 12; sec += 5)
        {
            var before = await AdvanceAsync(sec);
            if (before <= published) continue;
            published = before; var t0 = Stopwatch.StartNew();
            var targetBar = published - 1;                                           // a bar becomes scoreable when its successor is published (event-group proof)
            while (t0.Elapsed < TimeSpan.FromSeconds(15) && store.View.Records.Select(r => r.BarSeq).DefaultIfEmpty(0).Max() < targetBar)
            { var sr = Stopwatch.StartNew(); _ = store.View; viewReads.Add(sr.Elapsed.TotalMilliseconds); await Task.Delay(10); }
            latencies.Add(t0.Elapsed.TotalMilliseconds);
            var rec = store.View.Records.Where(r => r.BarSeq == targetBar).OrderByDescending(r => r.WindowBars).FirstOrDefault();
            if (rec?.PersistedAtUtc is { } p && rec.ComputedAtUtc is { } c) ackLat.Add((p - (c + shift)).TotalMilliseconds);   // ComputedAtUtc is on the shifted service clock; the journal stamps real time
            seen = targetBar;
        }
        var liveStats = await StatsAsync(obsDb.ConnectionString, dbName);
        H("3. Live bars: completed publication -> visible score, and persistence acknowledgement");
        P(string.Create(CultureInfo.InvariantCulture, $"{latencies.Count} live bars. Publication committed (harness) -> score visible in the store, which includes the durable acknowledgement and the publication marker: p50 {Pct(latencies, .5):F0} ms, p95 {Pct(latencies, .95):F0} ms, max {latencies.DefaultIfEmpty(double.NaN).Max():F0} ms (bounded by the 1 s poll interval; the Observer's `Updated` wake-up shortens it in production)."));
        P(string.Create(CultureInfo.InvariantCulture, $"Persistence acknowledgement (computed -> durable, from the records' own stamps): n={ackLat.Count}, p50 {Pct(ackLat, .5):F1} ms, p95 {Pct(ackLat, .95):F1} ms."));
        P($"Origins of the bars published while the service was running (bars > {initialBars}): {string.Join(", ", store.View.Records.Where(r => r.BarSeq > initialBars).GroupBy(r => r.Origin + "/" + (r.RecoveryReason ?? "-")).Select(g => g.Key + " x" + g.Count()))}.");
        P(string.Create(CultureInfo.InvariantCulture, $"`store.View` read (what the page does): p99 {Pct(viewReads, .99):F4} ms over {viewReads.Count} reads while the service was cycling."));
        P("Statements during the live phase. NOTE: the rows with ~900 calls are the harness's own Observer-recovery replays (AdvanceAsync, not the service); the service's own cost is the 12-call rows (one 40-bar window read per new bar)."); P(""); P(Table(liveStats, 8));

        // ---- phase 4: late-sidecar correction burst ----
        await using (var db = new AdaptiveObserverDbContext(obsOptions))
        {
            // simulate a late correction burst: bump the stored close of bars 8..27 so the engine's fingerprints change for 20 consecutive bars (windows 8..47 revise)
            var burstFrom = Math.Max(2, published - 30); var burstTo = burstFrom + 19;
            var rows = await db.FutureBars.Where(x => x.SessionId == sessionId && x.BarSeq >= burstFrom && x.BarSeq <= burstTo).ToListAsync();
            await ResetStatsAsync(obsDb.ConnectionString);
            var revBefore = store.View.Revisions; var cpuB0 = proc.TotalProcessorTime; var swB = Stopwatch.StartNew();
            foreach (var r in rows) r.Close += 0.25;
            await db.SaveChangesAsync();
            while (swB.Elapsed < TimeSpan.FromSeconds(60) && store.View.Revisions - revBefore < rows.Count) await Task.Delay(50);
            proc.Refresh(); var cpuBurst = (proc.TotalProcessorTime - cpuB0).TotalMilliseconds;
            await Task.Delay(500);
            var burstStats = await StatsAsync(obsDb.ConnectionString, dbName);
            H("4. Late-correction burst");
            P(string.Create(CultureInfo.InvariantCulture, $"{rows.Count} consecutive stored bars were changed at once (bars {burstFrom}-{burstTo}); the service produced {store.View.Revisions - revBefore} new revisions (corrections) in **{swB.Elapsed.TotalMilliseconds:F0} ms** (waits up to RecheckSeconds=20 for the next recheck), process CPU {cpuBurst:F0} ms, {burstStats.Sum(x => x.Calls)} statements, {burstStats.Sum(x => x.TotalMs):F0} ms DB time. No original line was rewritten (see journal check below)."));
            P(""); P(Table(burstStats, 8));
            // put the stored closes back (a second correction round, r2) so the Observer's own restart-parity check does not refuse the later recovery calls
            foreach (var r in rows) r.Close -= 0.25;
            var revMid = store.View.Revisions; await db.SaveChangesAsync();
            var swR = Stopwatch.StartNew(); long lastRev = -1; var stable = Stopwatch.StartNew();
            while (swR.Elapsed < TimeSpan.FromSeconds(90) && stable.Elapsed < TimeSpan.FromSeconds(24)) { if (store.View.Revisions != lastRev) { lastRev = store.View.Revisions; stable.Restart(); } await Task.Delay(100); }
            P($"Reverting the same {rows.Count} bars produced {store.View.Revisions - revMid} further revisions, settled after {swR.Elapsed.TotalSeconds - 24:F1} s after the first recheck (RecheckSeconds=20).");
            Flush();
        }

        P(Diag(store)); Flush();
        // ---- phase 5: persistence failure and recovery ----
        if (File.Exists(Path.Combine(opts.JournalRoot, day.ToString("yyyy-MM-dd"), "scores.jsonl")))
        {
            var journalFile = Path.Combine(opts.JournalRoot, day.ToString("yyyy-MM-dd"), "scores.jsonl");
            var beforeCount = File.ReadLines(journalFile).Count();
            await ResetStatsAsync(obsDb.ConnectionString);
            var lockedLatest = store.View.Records.Select(r => r.BarSeq).DefaultIfEmpty(0).Max();
            using var hold = new FileStream(journalFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);      // the journal volume stops accepting writes
            var failSw = Stopwatch.StartNew(); int lastPublished = published;
            for (var sec = 400; sec <= Seconds && failSw.Elapsed < TimeSpan.FromSeconds(25); sec += 20) { var n = await AdvanceAsync(sec); lastPublished = Math.Max(lastPublished, n); await Task.Delay(1000); }
            await ResetStatsAsync(obsDb.ConnectionString); await Task.Delay(TimeSpan.FromSeconds(10));       // a quiet window: only the service is querying now, still failing to persist
            var failState = store.View.Health?.State; var failVisibleMax = store.View.Records.Select(r => r.BarSeq).DefaultIfEmpty(0).Max();
            var failStats = await StatsAsync(obsDb.ConnectionString, dbName);
            var persistenceHealth = store.View.Persistence;
            H("5. Persistence failure and recovery");
            P($"scores.jsonl was held exclusively for {failSw.Elapsed.TotalSeconds:F0} s while the Observer kept publishing (published up to bar {lastPublished}). Health state during the outage: **{failState}**; persistence state {persistenceHealth?.State} (last error: {persistenceHealth?.LastError}); newest visible bar {failVisibleMax} (was {lockedLatest}); queue depth {persistenceHealth?.QueueDepth}/{persistenceHealth?.Capacity}.");
            P(string.Create(CultureInfo.InvariantCulture, $"Service-only DB activity during a 10 s quiet window of the outage: {failStats.Sum(x => x.Calls)} statements, {failStats.Sum(x => x.TotalMs):F1} ms DB time (it keeps polling, retries the held batch each cycle, and computes and publishes nothing new while it cannot persist)."));
            hold.Dispose();
            var recSw = Stopwatch.StartNew();
            while (recSw.Elapsed < TimeSpan.FromSeconds(60) && store.View.Records.Select(r => r.BarSeq).DefaultIfEmpty(0).Max() < lastPublished - 1) await Task.Delay(50);
            var recovered = store.View.Records.Select(r => r.BarSeq).DefaultIfEmpty(0).Max();
            P(string.Create(CultureInfo.InvariantCulture, $"After the lock was released the view reached bar {recovered} (published {lastPublished}) in **{recSw.Elapsed.TotalMilliseconds:F0} ms**; state {store.View.Health?.State}; records since the outage are labelled: {string.Join(", ", store.View.Records.Where(r => r.BarSeq > lockedLatest).GroupBy(r => r.Origin + "/" + (r.RecoveryReason ?? "-")).Select(g => g.Key + " x" + g.Count()))}."));
            await service.StopAsync(default);
            var all = File.ReadAllLines(journalFile).Select(ShadowRecord.TryParse).Where(x => x is not null).Select(x => x!).ToList();
            var ids = all.Select(r => r.RecordId).ToList();
            P($"Journal after the run: {all.Count} lines (was {beforeCount} before the outage), {ids.Distinct().Count()} distinct record ids, torn/unparseable lines {File.ReadAllLines(journalFile).Length - all.Count}, every record's `PersistedAtUtc` present: {all.All(r => r.PersistedAtUtc is not null)}.");
            var pub = new ShadowJournal(opts.JournalRoot, day).ReadPublications();
            P($"Publication markers: {pub.Count}; markers without a durable record: {pub.Keys.Count(k => !ids.Contains(k))} (must be 0: nothing is published before it is durable).");
            Assert.Equal(0, pub.Keys.Count(k => !ids.Contains(k)));
            Assert.Equal(ids.Count, ids.Distinct().Count());
        }

        // ---- plans ----
        plans.AppendLine("# EXPLAIN (GENERIC_PLAN) for the statements the service issues, on the scratch database after the run (tables are small: plan shape, not timing, is the evidence)").AppendLine();
        var seenSql = new HashSet<string>();
        foreach (var q in backfillStats.Concat(idleStats).Concat(liveStats).Where(q => q.Query.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)).OrderByDescending(q => q.TotalMs))
        {
            if (!seenSql.Add(q.Query)) continue;
            plans.AppendLine("## " + Short(q.Query)).AppendLine().AppendLine("Full text: `" + q.Query.Replace("\r", " ").Replace("\n", " ") + "`").AppendLine();
            try
            {
                // PREPARE + EXPLAIN EXECUTE with NULL arguments under force_generic_plan: the generic plan, with the $n placeholders unbound (Npgsql would try to bind them in a plain EXPLAIN).
                var useTicks = q.Query.Contains("ticks", StringComparison.OrdinalIgnoreCase) && !q.Query.Contains("adaptive_", StringComparison.OrdinalIgnoreCase);
                var n = System.Text.RegularExpressions.Regex.Matches(q.Query, @"\$(\d+)").Select(m => int.Parse(m.Groups[1].Value)).DefaultIfEmpty(0).Max();
                await using var c = new NpgsqlConnection(useTicks ? tickDbTemp.ConnectionString : obsDb.ConnectionString); await c.OpenAsync();
                await using (var set = new NpgsqlCommand("set plan_cache_mode = force_generic_plan", c)) await set.ExecuteNonQueryAsync();
                await using (var prep = new NpgsqlCommand("prepare mp as " + q.Query, c)) await prep.ExecuteNonQueryAsync();
                await using var cmd = new NpgsqlCommand("explain (costs off) execute mp(" + string.Join(", ", Enumerable.Repeat("null", n)) + ")", c);
                await using var r = await cmd.ExecuteReaderAsync();
                plans.AppendLine("```");
                while (await r.ReadAsync()) plans.AppendLine(r.GetString(0));
                plans.AppendLine("```");
            }
            catch (Exception ex) { plans.AppendLine("(plan not obtainable: " + ex.Message.Split('\n')[0] + ")"); }
            plans.AppendLine();
        }
        await File.WriteAllTextAsync(Path.Combine(outDir, "db_perf_report.md"), "# Market State V1 — DB-backed performance (scratch PostgreSQL)\n" + report);
        await File.WriteAllTextAsync(Path.Combine(outDir, "db_perf_plans.md"), plans.ToString());
        proc.Dispose();
    }
}
