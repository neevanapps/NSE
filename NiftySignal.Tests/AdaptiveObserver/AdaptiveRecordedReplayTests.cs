using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Domain.Configuration;
using NiftySignal.Domain.Entities;
using NiftySignal.Domain.Enums;
using NiftySignal.Host;
using NiftySignal.Persistence;
using Npgsql;
using Xunit.Abstractions;

namespace NiftySignal.Tests.AdaptiveObserver;

public sealed class RecordedFactAttribute : FactAttribute
{
    public RecordedFactAttribute()
    {
        if (!AdaptivePg.Available || Environment.GetEnvironmentVariable("NSE_RECORDED_SOURCE") is not { Length: > 0 }) Skip = "set NSE_RECORDED_SOURCE, NSE_RECORDED_PRIORS and NSE_ADAPTIVE_MIGRATION_TEST_DB";
    }
}

/// <summary>
/// One recorded session through the production Observer services (fixed 13,650 contracts), for comparing two builds on identical input. The recorded tick database and the prior-history database are only read
/// (read-only transactions; the priors are used as a CREATE DATABASE template). All output goes to disposable databases on the loopback scratch server and to files in NSE_RECORDED_OUT. Uses only members that
/// exist in release b2cfa74. This is a measurement and comparison, not the certification tool, and it declares no certification.
/// </summary>
[Collection("adaptive-postgres")]
public sealed class AdaptiveRecordedReplayTests(ITestOutputHelper output)
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static string Env(string name, string fallback = "") => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public bool Wall { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Wall ? (long)(Stopwatch.GetTimestamp() * (TimeSpan.TicksPerSecond / (double)Stopwatch.Frequency)) : Now.UtcTicks;
        public override DateTimeOffset GetUtcNow() => Wall ? DateTimeOffset.UtcNow : Now;
    }

    sealed class Log : ILoggerProvider
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public ILogger CreateLogger(string category) => new Logger(this);
        public void Dispose() { }

        sealed class Logger(Log owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> format)
            {
                var text = format(state, exception);
                if (level >= LogLevel.Warning || text.Contains("continues from checkpoint", StringComparison.Ordinal)) owner.Lines.Enqueue($"{level}: {text} {exception?.Message}".TrimEnd());
            }
        }
    }

    static string ReadOnly(string connection) => new NpgsqlConnectionStringBuilder(connection) { Options = "-c default_transaction_read_only=on", Pooling = false, CommandTimeout = 900 }.ConnectionString;
    static string Server(string database) => new NpgsqlConnectionStringBuilder(AdaptivePg.Maintenance!) { Database = database, CommandTimeout = 900 }.ConnectionString;

    static async Task ExecAsync(string connection, string sql)
    {
        await using var c = new NpgsqlConnection(connection);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 900 };
        await cmd.ExecuteNonQueryAsync();
    }

    static async Task<List<string>> QueryAsync(string connection, string sql)
    {
        await using var c = new NpgsqlConnection(connection);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 900 };
        await using var r = await cmd.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await r.ReadAsync()) rows.Add(string.Join(" | ", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "null" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture))));
        return rows;
    }

    static string TickTableSql => "SELECT CASE WHEN to_regclass('public.ticks_all') IS NOT NULL THEN 'ticks_all' ELSE 'ticks' END";

    /// <summary>Checks the comparison tool itself on synthetic reference databases it creates and drops. Runs only with NSE_RECORDED_SELFTEST=1.</summary>
    [PgMigrationFact]
    public async Task SelfTest_OnSyntheticReferences()
    {
        if (Env("NSE_RECORDED_SELFTEST") != "1") return;
        await using var source = await TempAdaptiveDatabase.CreateAsync("niftysignal_rec_selfsrc_test_");
        await using var priors = await TempAdaptiveDatabase.CreateAsync("niftysignal_rec_selfpri_test_");
        await priors.MigrateAsync();
        var day = PauseWorld.Day;
        // the session start requires the frozen discovery days to exist; empty placeholder sessions are enough for this check of the tool
        await using (var db = priors.Context())
        {
            foreach (var date in OpeningVolumeProjectionV1.DiscoveryOutOfFold.Keys.Where(x => x < day))
            {
                var seed = AdaptiveWeak2ObservationServiceTests.Context().Session;
                seed.Id = 0; seed.TradeDate = date; seed.ModelVersion = OpeningVolumeProjectionV1.ModelVersion; seed.IsHistoricalSeed = true;
                db.Sessions.Add(seed);
            }

            await db.SaveChangesAsync();
        }

        await using (var db = new NiftySignalDbContext(new DbContextOptionsBuilder<NiftySignalDbContext>().UseNpgsql(source.ConnectionString).Options))
        {
            await db.Database.EnsureCreatedAsync();
            db.Instruments.Add(new Instrument { Token = "NIFTYSPOT", Exchange = Exchange.Nse, TradingSymbol = "Nifty 50", InstrumentType = InstrumentType.Index, Underlying = "NIFTY", AsOfDate = day });
            db.Instruments.Add(new Instrument { Token = "FUT", Exchange = Exchange.Nfo, TradingSymbol = "NIFTYFUT", InstrumentType = InstrumentType.Future, Underlying = "NIFTY", ExpiryDate = day.AddDays(20), LotSize = 65, AsOfDate = day });
            foreach (var o in PauseWorld.Chain())
                db.Instruments.Add(new Instrument { Token = o.Token, Exchange = Exchange.Nfo, TradingSymbol = o.TradingSymbol + o.Token, InstrumentType = InstrumentType.Option, Underlying = "NIFTY", ExpiryDate = o.ExpiryDate, StrikePrice = (decimal)o.Strike, OptionType = o.OptionType, LotSize = 65, AsOfDate = day });
            db.Ticks.AddRange(PauseWorld.Ticks(1500, 2));
            await db.SaveChangesAsync();
        }

        NpgsqlConnection.ClearAllPools();
        Environment.SetEnvironmentVariable("NSE_RECORDED_SOURCE", source.ConnectionString);
        Environment.SetEnvironmentVariable("NSE_RECORDED_PRIORS", priors.ConnectionString);
        Environment.SetEnvironmentVariable("NSE_RECORDED_DAY", day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable("NSE_RECORDED_START_IST", "09:35:00");
        await Coverage();
        foreach (var run in new[] { "live", "restart", "faults" })
        {
            Environment.SetEnvironmentVariable("NSE_RECORDED_RUN", run);
            Environment.SetEnvironmentVariable("NSE_RECORDED_FAULT_EVERY", "7");
            await Replay();
        }
    }

    /// <summary>What the recording holds. Read-only on all three reference databases.</summary>
    [RecordedFact]
    public async Task Coverage()
    {
        var report = new StringBuilder();
        void Add(string title, IEnumerable<string> rows) { report.AppendLine("## " + title); foreach (var row in rows) report.AppendLine(row); }
        var source = ReadOnly(Env("NSE_RECORDED_SOURCE"));
        var table = (await QueryAsync(source, TickTableSql))[0];
        Add($"tables (tick table used: {table})", await QueryAsync(source, "SELECT relname, n_live_tup FROM pg_stat_user_tables ORDER BY 1"));
        Add("indexes", await QueryAsync(source, "SELECT tablename, indexdef FROM pg_indexes WHERE schemaname = 'public' ORDER BY 1, 2"));
        Add("ticks: count | first id | last id | first received IST | last received IST | distinct tokens | rows with fifth depth level", await QueryAsync(source,
            $"SELECT count(*), min(\"Id\"), max(\"Id\"), min(\"ReceivedAt\") AT TIME ZONE 'Asia/Kolkata', max(\"ReceivedAt\") AT TIME ZONE 'Asia/Kolkata', count(DISTINCT \"Token\"), count(*) FILTER (WHERE bid5_price > 0 OR ask5_price > 0) FROM {table}"));
        Add("ticks per IST hour: hour | count | distinct tokens", await QueryAsync(source, $"SELECT date_trunc('hour', \"ReceivedAt\" AT TIME ZONE 'Asia/Kolkata'), count(*), count(DISTINCT \"Token\") FROM {table} GROUP BY 1 ORDER BY 1"));
        Add("instruments by date and type: date | type | instruments | with ticks | ticks", await QueryAsync(source,
            $"SELECT i.\"AsOfDate\", i.\"InstrumentType\", count(DISTINCT i.\"Token\"), count(DISTINCT t.\"Token\"), coalesce(sum(t.n), 0) FROM instruments i LEFT JOIN (SELECT \"Token\", count(*) n FROM {table} GROUP BY 1) t ON t.\"Token\" = i.\"Token\" GROUP BY 1, 2 ORDER BY 1, 2"));
        Add("gaps over 5 s between consecutive receive times: from IST | seconds", await QueryAsync(source,
            $"SELECT p AT TIME ZONE 'Asia/Kolkata', round(extract(epoch FROM r - p)::numeric, 1) FROM (SELECT \"ReceivedAt\" r, lag(\"ReceivedAt\") OVER (ORDER BY \"ReceivedAt\") p FROM {table}) g WHERE r - p > interval '5 seconds' ORDER BY r - p DESC LIMIT 20"));
        Add("rows whose receive time is more than 1 s before an earlier id's (out of order)", await QueryAsync(source,
            $"SELECT count(*) FROM (SELECT \"ReceivedAt\" r, max(\"ReceivedAt\") OVER (ORDER BY \"Id\" ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) m FROM {table}) x WHERE m - r > interval '1 second'"));
        Add("equal receive instants: instants shared by several rows | rows in them", await QueryAsync(source, $"SELECT count(*), coalesce(sum(n), 0) FROM (SELECT count(*) n FROM {table} GROUP BY \"ReceivedAt\" HAVING count(*) > 1) x"));
        foreach (var (name, connection) in new[] { ("priors", ReadOnly(Env("NSE_RECORDED_PRIORS"))), ("earlier replay output", Env("NSE_RECORDED_OBSERVER") is { Length: > 0 } o ? ReadOnly(o) : "") })
        {
            if (connection.Length == 0) continue;
            await using var db = new AdaptiveObserverDbContext(new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseNpgsql(connection).Options);
            var bars = await db.FutureBars.AsNoTracking().GroupBy(x => x.SessionId).Select(g => new { g.Key, Count = g.Count(), First = g.Min(x => x.BarSeq), Last = g.Max(x => x.BarSeq), End = g.Max(x => x.EndAvailableAtUtc) }).ToListAsync();
            var sessions = await db.Sessions.AsNoTracking().OrderBy(x => x.TradeDate).ToListAsync();
            Add($"{name}: day | historical seed | model | bar volume | bars | first-last | last bar end IST", sessions.Select(s =>
            {
                var b = bars.FirstOrDefault(x => x.Key == s.Id);
                return $"{s.TradeDate:yyyy-MM-dd} | {s.IsHistoricalSeed} | {s.ModelVersion} | {s.BaseBarVolume} | {b?.Count ?? 0} | {b?.First}-{b?.Last} | {b?.End.ToOffset(Ist):HH:mm:ss}";
            }));
        }

        await WriteAsync("coverage.txt", report.ToString());
    }

    /// <summary>NSE_RECORDED_RUN: "live" (default), "restart" (process dropped at 75% of the recording), "faults" (every Nth observation batch fails).</summary>
    [RecordedFact]
    public async Task Replay()
    {
        var run = Env("NSE_RECORDED_RUN", "live");
        var day = DateOnly.Parse(Env("NSE_RECORDED_DAY", "2026-11-23"), CultureInfo.InvariantCulture);
        var report = new StringBuilder();
        void Line(FormattableString text) { var line = FormattableString.Invariant(text); output.WriteLine(line); report.AppendLine(line); }
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var sourceName = "niftysignal_rec_src_test_" + suffix;
        var observerName = "niftysignal_rec_obs_test_" + suffix;
        var reference = ReadOnly(Env("NSE_RECORDED_SOURCE"));
        var priors = new NpgsqlConnectionStringBuilder(Env("NSE_RECORDED_PRIORS"));
        Assert.Equal(new NpgsqlConnectionStringBuilder(AdaptivePg.Maintenance!).Port, priors.Port);
        try
        {
            // ---- staging: the recording, unchanged and with its ids, into a disposable source database
            await ExecAsync(Server("postgres"), $"CREATE DATABASE {sourceName}");
            await using (var db = new NiftySignalDbContext(new DbContextOptionsBuilder<NiftySignalDbContext>().UseNpgsql(Server(sourceName)).Options)) await db.Database.EnsureCreatedAsync();
            var table = (await QueryAsync(reference, TickTableSql))[0];
            var from = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), Ist).ToUniversalTime();
            var window = FormattableString.Invariant($"\"ReceivedAt\" >= '{from:yyyy-MM-dd HH:mm:ss}+00' AND \"ReceivedAt\" < '{from.AddDays(1):yyyy-MM-dd HH:mm:ss}+00'");
            await ExecAsync(Server(sourceName), "CREATE TABLE staged_ticks (LIKE ticks)");
            await CopyAsync(reference, Server(sourceName), "instruments", "instruments", "instruments", $"\"AsOfDate\" = date '{day:yyyy-MM-dd}'");
            await CopyAsync(reference, Server(sourceName), "ticks", table, "staged_ticks", window);
            await ExecAsync(Server(sourceName), "CREATE UNIQUE INDEX ON staged_ticks (\"Id\"); ANALYZE staged_ticks;");
            var ids = new List<long>(); var received = new List<DateTimeOffset>();
            await using (var c = new NpgsqlConnection(Server(sourceName)))
            {
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand("SELECT \"Id\", \"ReceivedAt\" FROM staged_ticks ORDER BY \"Id\"", c) { CommandTimeout = 900 };
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync()) { ids.Add(r.GetInt64(0)); received.Add(r.GetFieldValue<DateTimeOffset>(1)); }
            }

            Assert.NotEmpty(ids);
            await ExecAsync(Server("postgres"), $"CREATE DATABASE {observerName} TEMPLATE \"{priors.Database}\"");

            var probe = new Probe();
            var clock = new Clock();
            var log = new Log();
            ServiceProvider Process()
            {
                var s = new ServiceCollection();
                s.AddLogging(b => b.SetMinimumLevel(LogLevel.Information).AddProvider(log));
                s.AddDbContext<NiftySignalDbContext>(o => o.UseNpgsql(Server(sourceName)).AddInterceptors(probe.SourceReads));
                s.AddDbContext<AdaptiveObserverDbContext>(o => o.UseNpgsql(Server(observerName)).AddInterceptors(probe.Heartbeats, probe.ObserverReads));
                s.AddOptions<PricingOptions>();
                s.Configure<DashboardPushOptions>(o => o.HubUrl = "http://127.0.0.1:1/hubs/never-connected");
                var recovery = new AdaptiveRecoveryOptions { CheckpointsEnabled = true, CheckpointIntervalSeconds = 60 };
                s.AddSingleton(Options.Create(recovery));
                s.AddSingleton(Options.Create(new Top5MicrostructureOptions { Enabled = true, OptionsEnabled = true }));
                s.AddSingleton<AdaptiveSourceTickReader>(); s.AddSingleton<AdaptiveDepthTickReader>(); s.AddSingleton<FuturesDepth5Gateway>();
                s.AddSingleton<AdaptiveHistoricalBootstrapService>(); s.AddSingleton<AdaptiveObserverPersistence>();
                s.AddSingleton(sp => new AdaptiveSessionCoordinator(sp.GetRequiredService<AdaptiveSourceTickReader>(), sp.GetRequiredService<IOptionsMonitor<PricingOptions>>(),
                    sp.GetRequiredService<ILogger<AdaptiveSessionCoordinator>>(), AdaptiveClockMode.Fixed13650, sp.GetRequiredService<IOptions<AdaptiveRecoveryOptions>>()));
                s.AddSingleton<AdaptiveSupplementalPersistence>(); s.AddSingleton<AdaptiveSessionSupplementalService>(); s.AddSingleton<AdaptiveWeak2ObservationService>();
                s.AddSingleton(sp => new AdaptiveCheckpointStore(sp.GetRequiredService<AdaptiveObserverPersistence>(), sp.GetRequiredService<ILogger<AdaptiveCheckpointStore>>(),
                    sp.GetRequiredService<IOptions<AdaptiveRecoveryOptions>>(), clock));
                s.AddSingleton<AdaptiveStateRecoveryService>(); s.AddSingleton<AdaptiveEndedSessionRecoveryService>(); s.AddSingleton<DashboardPushClient>(); s.AddSingleton<AdaptiveObserverWorker>();
                return s.BuildServiceProvider();
            }

            var cursor = 0;
            long lastFed = 0;
            var analyzed = -1;
            async Task FeedAsync(DateTimeOffset through)
            {
                var upto = cursor;
                while (upto < received.Count && received[upto] <= through) upto++;
                if (upto == cursor) return;
                await ExecAsync(Server(sourceName), $"INSERT INTO ticks SELECT * FROM staged_ticks WHERE \"Id\" > {lastFed} AND \"Id\" <= {ids[upto - 1]} ORDER BY \"Id\"");
                lastFed = ids[upto - 1]; cursor = upto;
                // planner statistics kept roughly current, as autovacuum would on a live server
                if (analyzed < 0 || cursor - analyzed >= Math.Max(5_000, analyzed / 10)) { await ExecAsync(Server(sourceName), "ANALYZE ticks"); analyzed = cursor; }
            }

            DateTimeOffset At(string time) => new DateTimeOffset(day.ToDateTime(TimeOnly.Parse(time, CultureInfo.InvariantCulture)), Ist).ToUniversalTime();
            var start = At(Env("NSE_RECORDED_START_IST", "09:30:05"));
            var lastReceived = received.Max();
            var end = lastReceived.AddSeconds(5) < At("15:35:00") ? lastReceived.AddSeconds(5) : At("15:35:00");
            Assert.True(start < end, "the recording ends before the start time");
            var crashAt = start + (end - start) * 0.75;
            var delay = int.Parse(Env("NSE_RECORDED_DELAY_MS", "0"), CultureInfo.InvariantCulture);
            var faultEvery = int.Parse(Env("NSE_RECORDED_FAULT_EVERY", "40"), CultureInfo.InvariantCulture);
            // failures are injected into live polls only: a recovery that needs more batches than the failure interval could otherwise never finish
            var batches = 0; var injected = 0; var polling = false;
            System.Data.Common.DbCommand? sample = null;
            probe.SourceReads.Before = async (command, ct) =>
            {
                if (!Probe.Reads.IsObservationBatch(command)) return;
                batches++;
                sample ??= (System.Data.Common.DbCommand)((NpgsqlCommand)command).Clone();
                if (delay > 0) await Task.Delay(delay, ct);
                if (run == "faults" && polling && batches % faultEvery == 0) { injected++; throw new TimeoutException("injected source batch failure"); }
            };

            var durations = new ConcurrentDictionary<string, ConcurrentQueue<double>>();
            _ = AdaptiveLiveTelemetry.Source.Name;
            using var listener = new ActivityListener
            {
                ShouldListenTo = s => s == AdaptiveLiveTelemetry.Source,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
                ActivityStopped = a => durations.GetOrAdd(a.OperationName, _ => new()).Enqueue(a.Duration.TotalMilliseconds),
            };
            ActivitySource.AddActivityListener(listener);

            var recoveries = new List<string>();
            var provider = Process();
            async Task<AdaptiveObserverWorker.LiveState> RecoverAsync(DateTimeOffset now, string why)
            {
                clock.Now = now; clock.Wall = true; polling = false;
                var began = Stopwatch.GetTimestamp();
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        var state = await provider.GetRequiredService<AdaptiveObserverWorker>().TryStartOrRecoverAsync(day, now, default) ?? throw new InvalidOperationException("the session did not start");
                        var ended = Stopwatch.GetTimestamp();
                        recoveries.Add(FormattableString.Invariant($"{why} at {now.ToOffset(Ist):HH:mm:ss}: {Stopwatch.GetElapsedTime(began, ended).TotalMilliseconds:0} ms, attempts {attempt}, longest heartbeat silence {probe.Heartbeats.LongestSilenceMs(began, ended):0} ms, completed bars {state.Engine.FutureBars.Count(x => x.IsComplete)}"));
                        clock.Wall = false; polling = true;
                        return state;
                    }
                    // the injected failure arrives wrapped by Entity Framework, so the whole exception chain is examined
                    catch (Exception ex) when (attempt < 20 && ex.GetBaseException() is TimeoutException) { }
                }
            }

            await FeedAsync(start);
            var live = await RecoverAsync(start, "start");
            var polls = new List<double>(); var lags = new List<double>();
            double silence = 0; long peakHeap = 0; var crashed = false;
            var queriesBefore = (Source: probe.SourceReads.Milliseconds.Count, Observer: probe.ObserverReads.Milliseconds.Count);
            var wall = Stopwatch.StartNew();
            for (var now = start.AddSeconds(1); ; now = now.AddSeconds(1))
            {
                if (now > end) now = end;
                if (run == "restart" && !crashed && now >= crashAt)
                {
                    crashed = true;
                    await provider.DisposeAsync();                       // abrupt: no close, no flush
                    now = now.AddSeconds(60);
                    await FeedAsync(now);
                    provider = Process();
                    live = await RecoverAsync(now, "restart");
                    continue;
                }

                clock.Now = now;
                await FeedAsync(now);
                var a = Stopwatch.GetTimestamp();
                try
                {
                    await provider.GetRequiredService<AdaptiveObserverWorker>().PollLiveAsync(live, now, default, forceRuntimeFlush: now >= end);
                }
                catch (Exception ex) when (run == "faults")
                {
                    log.Lines.Enqueue($"poll failed at {now.ToOffset(Ist):HH:mm:ss}: {ex.Message}");
                    await provider.DisposeAsync();
                    provider = Process();
                    live = await RecoverAsync(now, "after failed poll");
                }

                var b = Stopwatch.GetTimestamp();
                var took = Stopwatch.GetElapsedTime(a, b).TotalMilliseconds;
                polls.Add(took);
                if (live.LastProcessedAvailableAt is { } through) lags.Add((now - through).TotalMilliseconds + took);
                if (took > 1000) silence = Math.Max(silence, probe.Heartbeats.LongestSilenceMs(a, b));
                if (polls.Count % 50 == 0) peakHeap = Math.Max(peakHeap, GC.GetTotalMemory(false));
                if (now >= end) break;
            }

            var session = live.Context.Session.Id;
            probe.SourceReads.Before = null;
            await provider.GetRequiredService<AdaptiveObserverWorker>().CloseCurrentSessionAsync(live, default);
            var service = provider.GetRequiredService<AdaptiveWeak2ObservationService>();

            static string Stats(IEnumerable<double> values)
            {
                var v = values.OrderBy(x => x).ToList();
                return v.Count == 0 ? "none" : FormattableString.Invariant($"n {v.Count}, median {v[v.Count / 2]:0.0}, p95 {v[(int)(v.Count * .95)]:0.0}, p99 {v[(int)(v.Count * .99)]:0.0}, max {v[^1]:0} ms, total {v.Sum() / 1000:0.0} s");
            }

            var build = typeof(AdaptiveWeak2ObservationService).Assembly.Location;
            Line($"run {run}, day {day:yyyy-MM-dd}, runtime assembly sha256 {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(build)))[..16]}, added delay per observation batch {delay} ms");
            Line($"input: {ids.Count} ticks, replayed {start.ToOffset(Ist):HH:mm:ss} to {end.ToOffset(Ist):HH:mm:ss} IST at 1 s polls, wall {wall.Elapsed.TotalSeconds:0} s");
            Line($"poll duration: {Stats(polls)}");
            Line($"polls over 1 s {polls.Count(x => x > 1000)}, over 2 s {polls.Count(x => x > 2000)}, over 5 s {polls.Count(x => x > 5000)}, over 30 s {polls.Count(x => x > 30000)}; longest heartbeat silence inside a poll over 1 s: {silence:0} ms");
            Line($"simulated processing lag at poll end (poll time - processed through + poll duration; includes the 2 s ordering lag): {Stats(lags)}");
            foreach (var (name, values) in durations.OrderBy(x => x.Key)) Line($"stage {name}: {Stats(values)}");
            Line($"source queries {probe.SourceReads.Milliseconds.Count - queriesBefore.Source} (execution {Stats(probe.SourceReads.Milliseconds.Skip(queriesBefore.Source))}); observer queries {probe.ObserverReads.Milliseconds.Count - queriesBefore.Observer}");
            Line($"observation batches {batches}, injected failures {injected}, peak cached ticks {service.PeakCachedTicks}, peak sampled heap {peakHeap / 1048576.0:0} MB, process peak working set {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / 1048576.0:0} MB");
            foreach (var r in recoveries) Line($"recovery: {r}");

            await using (var db = new AdaptiveObserverDbContext(new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseNpgsql(Server(observerName)).Options))
            {
                var row = await db.Sessions.AsNoTracking().SingleAsync(x => x.Id == session);
                var runtime = await db.Runtime.AsNoTracking().SingleAsync(x => x.SessionId == session);
                var bars = await db.FutureBars.AsNoTracking().Where(x => x.SessionId == session).OrderBy(x => x.BarSeq).ToListAsync();
                var observations = await db.Weak2Observations.AsNoTracking().Where(x => x.SessionId == session).GroupBy(x => x.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
                Line($"session: model {row.ModelVersion}, bar volume {row.BaseBarVolume}, strong threshold {row.StrongThreshold}; status {runtime.RuntimeStatus}; last error {runtime.LastError ?? "none"}");
                Line($"bars: {bars.Count}, BarSeq {bars.FirstOrDefault()?.BarSeq}-{bars.LastOrDefault()?.BarSeq}, bars not at 13650: {bars.Count(x => x.Volume != 13650)}; observations {string.Join(", ", observations.Select(s => $"{s.Key}={s.Count}"))}");
            }

            await DumpAsync(Server(observerName), session, Path.Combine(Out(), $"{Env("NSE_RECORDED_BUILD", "build")}-{run}-rows"), Line);

            // ---- the plan of the incremental observation read on this data, at three cursor positions
            if (sample is NpgsqlCommand batch)
            {
                await ExecAsync(Server(sourceName), "ANALYZE ticks");
                Line($"observation batch SQL: {batch.CommandText.ReplaceLineEndings(" ")}");
                foreach (var behind in new[] { 100, 2000, 50000 })
                {
                    await using var c = new NpgsqlConnection(Server(sourceName));
                    await c.OpenAsync();
                    await using var cmd = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS) " + batch.CommandText, c);
                    foreach (NpgsqlParameter p in batch.Parameters) cmd.Parameters.Add(p.Clone());
                    var cursorParameter = cmd.Parameters.Cast<NpgsqlParameter>().FirstOrDefault(p => p.Value is long);
                    if (cursorParameter is not null) cursorParameter.Value = ids[Math.Max(0, ids.Count - behind - 1)];
                    Line($"plan with the cursor {behind} rows before the end:");
                    await using var r = await cmd.ExecuteReaderAsync();
                    while (await r.ReadAsync()) Line($"    {r.GetString(0)}");
                }
            }

            Line($"warnings and checkpoint messages ({log.Lines.Count}):");
            foreach (var group in log.Lines.GroupBy(x => x.Length > 90 ? x[..90] : x).OrderByDescending(g => g.Count()).Take(30)) Line($"    {group.Count()} x {group.First()}");
            await provider.DisposeAsync();
            await WriteAsync($"{Env("NSE_RECORDED_BUILD", "build")}-{run}.txt", report.ToString());
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            foreach (var name in new[] { sourceName, observerName }) await ExecAsync(Server("postgres"), $"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
        }
    }

    static string Out() => Directory.CreateDirectory(Env("NSE_RECORDED_OUT", Path.Combine(Path.GetTempPath(), "nse-recorded"))).FullName;
    static Task WriteAsync(string name, string text) => File.WriteAllTextAsync(Path.Combine(Out(), name), text);

    /// <summary>Binary copy by the columns of the destination table, so every stored field arrives unchanged.</summary>
    static async Task CopyAsync(string sourceCs, string targetCs, string columnsOf, string sourceTable, string targetTable, string where)
    {
        var columns = await QueryAsync(targetCs, $"SELECT column_name FROM information_schema.columns WHERE table_schema = 'public' AND table_name = '{columnsOf}' ORDER BY ordinal_position");
        var list = string.Join(", ", columns.Select(c => $"\"{c}\""));
        await using var from = new NpgsqlConnection(sourceCs);
        await from.OpenAsync();
        await using var to = new NpgsqlConnection(targetCs);
        await to.OpenAsync();
        await using var export = await from.BeginRawBinaryCopyAsync($"COPY (SELECT {list} FROM {sourceTable} WHERE {where}) TO STDOUT (FORMAT BINARY)");
        await using var import = await to.BeginRawBinaryCopyAsync($"COPY {targetTable} ({list}) FROM STDIN (FORMAT BINARY)");
        await export.CopyToAsync(import);
    }

    /// <summary>Every persisted market row of the session, without surrogate keys and write instants: one file and one hash per table.</summary>
    static async Task DumpAsync(string connection, long sessionId, string directory, Action<FormattableString> line)
    {
        Directory.CreateDirectory(directory);
        await using var db = new AdaptiveObserverDbContext(new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseNpgsql(connection).Options);
        static bool Written(PropertyInfo p) => p.Name == "Id" || (p.PropertyType == typeof(DateTimeOffset) || p.PropertyType == typeof(DateTimeOffset?))
            && new[] { "Created", "Computed", "Attested", "Verified", "Published", "Recorded", "Updated", "Persisted", "Occurred", "Detected" }.Any(p.Name.Contains);
        static string Text(PropertyInfo p, object? value) => p.Name is "ResidualAnchorCompletedAtUtc" or "ResolvedAtUtc" ? value is null ? "null" : "set" : JsonSerializer.Serialize(value);
        async Task Table<T>(string name, IQueryable<T> query) where T : class
        {
            var properties = typeof(T).GetProperties().Where(p => !Written(p)).OrderBy(p => p.Name).ToArray();
            var rows = (await query.AsNoTracking().ToListAsync()).Select(row => string.Join('|', properties.Select(p => $"{p.Name}={Text(p, p.GetValue(row))}"))).Order(StringComparer.Ordinal).ToList();
            await File.WriteAllLinesAsync(Path.Combine(directory, name + ".txt"), rows);
            line($"fingerprint {name}: {rows.Count} rows, {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', rows))))}");
        }

        await Table("session", db.Sessions.Where(x => x.Id == sessionId)); await Table("sessionSupplemental", db.SessionSupplemental.Where(x => x.SessionId == sessionId));
        await Table("bars", db.FutureBars.Where(x => x.SessionId == sessionId)); await Table("rolling", db.RollingStates.Where(x => x.SessionId == sessionId));
        await Table("bands", db.OptionBandBars.Where(x => x.SessionId == sessionId)); await Table("residuals", db.OptionResidualBars.Where(x => x.SessionId == sessionId));
        await Table("futures", db.FuturesSupplemental.Where(x => x.SessionId == sessionId)); await Table("basis", db.BasisSupplemental.Where(x => x.SessionId == sessionId));
        await Table("options", db.OptionsSupplemental.Where(x => x.SessionId == sessionId)); await Table("strikes", db.OptionStrikeBars.Where(x => x.SessionId == sessionId));
        await Table("strikeAttestations", db.StrikeAttestations.Where(x => x.SessionId == sessionId)); await Table("closeAtm", db.BarCloseAtm.Where(x => x.SessionId == sessionId));
        await Table("depth5", db.FuturesDepth5.Where(x => x.SessionId == sessionId)); await Table("optionsDepth5", db.OptionsDepth5.Where(x => x.SessionId == sessionId));
        await Table("optionsDepth5Attestations", db.OptionsDepth5Attestations.Where(x => x.SessionId == sessionId));
        await Table("observations", db.Weak2Observations.Where(x => x.SessionId == sessionId)); await Table("anchors", db.ResidualAnchorComponents.Where(x => x.SessionId == sessionId));
        await Table("health", db.ProjectionHealth.Where(x => x.SessionId == sessionId)); await Table("publications", db.BarPublications.Where(x => x.SessionId == sessionId));
    }
}
