// REDUCED-SCOPE MARKET REPLAY of one recorded day, at 1x, into scratch databases only.
//
//   ADAPTIVE_PERF_STAGES=replay-prepare   copy the day's instruments and ticks (all stored columns, original ids and timestamps) into the scratch cluster and build the Observer's prior-session history from the
//                                         read-only source. Needs the source password (pgpass) once.
//   ADAPTIVE_PERF_STAGES=replay           reset the replay databases from that copy and run: feeder -> replay tick table -> production Observer -> production Execution service. The source is not opened.
//
//   ADAPTIVE_PERF_STAGES=replay-analyze   checks the Greek figures and counts the depth coverage causes of the replayed session (ReplayAnalysis.cs); read-only.
//   ADAPTIVE_PERF_STAGES=replay-diagnose  session manifest (source against the staged history), session-open Greeks and paper entries (ReplayDiagnose.cs); read-only, needs the source password.
//
//   ADAPTIVE_PERF_STAGES=replay-preserve  copies the finished run (databases, logs, reports) with a manifest (ReplayEvidence.cs). replay-prepare and a replay without resume refuse to
//                                         replace a run that has not been preserved this way.
//
//   ADAPTIVE_REPLAY_DAY             yyyy-MM-dd (2026-11-23)
//   ADAPTIVE_REPLAY_START_IST       simulated start (09:14:00)
//   ADAPTIVE_REPLAY_END_IST         simulated end (15:35:30)
//   ADAPTIVE_REPLAY_PERSIST_LAG_MS  a tick becomes visible this long after its recorded receive time (250)
//   ADAPTIVE_REPLAY_RESUME          "1" keeps the replay databases of an interrupted run (recovery tests) and starts at ADAPTIVE_REPLAY_START_IST, which is then required
//   ADAPTIVE_REPLAY_DASHBOARD       dashboard origin for pushes and the printed links (http://localhost:5210)
//   ADAPTIVE_REPLAY_REPO            repository root (current directory)
//
// The Dashboard (replay mode) reads the published clock from replay_clock and receives each newly visible tick over the production push hub, as it would from the Host.
//
// NOT replayed: the Host (broker session, websocket decoding, instrument resolution, tick persistence), the services' own host loops and market-window gates (the Observer's loop is repeated here; the Execution
// service's worker is the production one), Windows service hosting, and Telegram (a local stub records messages). The clock of the machine is never changed: the Observer and Execution get a TimeProvider that
// runs at real speed from the recorded day. Observer code that stamps metadata from the system clock still writes today's time (recovery heartbeat and recovery timestamps, verification instants).

using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Domain.Configuration;
using NiftySignal.ExecutionService;
using NiftySignal.Host;
using NiftySignal.Notifications;
using NiftySignal.Persistence;
using Serilog;
using Serilog.Extensions.Logging;

static class MarketReplay
{
    const string TickDb = "replay_trading", LedgerDb = "replay_ledger", PriorsDb = "replay_observer_priors", Marker = "NiftySignal market replay scratch";
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    /// <summary>Real speed, shifted into the recorded day. Only the current instant moves: delays and elapsed times stay real.</summary>
    sealed class ReplayClock(TimeSpan shift) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() - shift;
    }

    sealed class LocalTelegram(string file) : ITelegramTextSender
    {
        public int Count;

        public async Task<TelegramDocumentResult> SendAsync(string text, CancellationToken ct)
        {
            await File.AppendAllTextAsync(file, $"{DateTimeOffset.Now:O}\n{text}\n\n", ct);
            return new TelegramDocumentResult(TelegramDocumentOutcome.Sent, Interlocked.Increment(ref Count));
        }
    }

    static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    public static async Task<int> RunAsync(bool prepare, bool analyze, bool diagnose, bool preserve, NpgsqlConnectionStringBuilder source, NpgsqlConnectionStringBuilder admin, string outDir)
    {
        if (admin.Host is not ("127.0.0.1" or "localhost" or "::1") || admin.Port == 5432 || admin.Port == source.Port)
        {
            Console.Error.WriteLine("Refusing to run: the replay databases must be on a loopback scratch cluster with its own port (not 5432, not the source's).");
            return 2;
        }

        var day = DateOnly.Parse(Env("ADAPTIVE_REPLAY_DAY", "2026-11-23"));
        if (preserve) return await ReplayEvidence.PreserveAsync(day, admin, outDir);
        if (analyze) return await ReplayAnalysis.RunAsync(day, admin, outDir);      // reads the scratch observer database only
        if (diagnose) return await ReplayDiagnose.RunAsync(day, source, admin, outDir);       // every connection read-only
        var repo = Path.GetFullPath(Env("ADAPTIVE_REPLAY_REPO", Directory.GetCurrentDirectory()));
        if (!File.Exists(Path.Combine(repo, "NiftySignal.slnx"))) { Console.Error.WriteLine($"'{repo}' is not the repository root (set ADAPTIVE_REPLAY_REPO)."); return 2; }
        // prepare and a run without resume drop, recreate and truncate the replay databases: never over a run that is not preserved
        if ((prepare || Env("ADAPTIVE_REPLAY_RESUME", "0") != "1") && !await ReplayEvidence.MayDestroyAsync(admin, outDir)) return 2;
        return prepare ? await PrepareAsync(day, repo, source, admin) : await ReplayAsync(day, repo, admin, outDir);
    }

    // ------------------------------------------------------------------------------------------------ databases (scratch only)

    static string Cs(NpgsqlConnectionStringBuilder admin, string database) => new NpgsqlConnectionStringBuilder(admin.ConnectionString) { Database = database }.ConnectionString;

    static async Task ExecAsync(string connectionString, string sql)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 900 };
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Drops and creates one of the replay's own databases. A database of that name that this tool did not create is never touched.</summary>
    static async Task RecreateAsync(NpgsqlConnectionStringBuilder admin, string name, string? template = null)
    {
        NpgsqlConnection.ClearAllPools();
        await using (var c = new NpgsqlConnection(Cs(admin, "postgres")))
        {
            await c.OpenAsync();
            await using var check = new NpgsqlCommand("SELECT coalesce(shobj_description(oid, 'pg_database'), '') FROM pg_database WHERE datname = @n", c);
            check.Parameters.AddWithValue("n", name);
            if (await check.ExecuteScalarAsync() is string comment && comment != Marker)
                throw new InvalidOperationException($"database '{name}' exists on the scratch cluster and was not created by the replay: it is left untouched. Rename or drop it yourself if it is disposable.");
        }

        await ExecAsync(Cs(admin, "postgres"), $"DROP DATABASE IF EXISTS {name} WITH (FORCE)");
        await ExecAsync(Cs(admin, "postgres"), template is null ? $"CREATE DATABASE {name}" : $"CREATE DATABASE {name} TEMPLATE {template}");
        await ExecAsync(Cs(admin, "postgres"), $"COMMENT ON DATABASE {name} IS '{Marker}'");
    }

    /// <summary>The databases a run writes, in their starting state: the observer holding only the prior-session history, and an empty paper ledger.</summary>
    static async Task RecreateRunDatabasesAsync(NpgsqlConnectionStringBuilder admin, string repo)
    {
        await RecreateAsync(admin, AdaptiveObserverDbContext.DatabaseName, PriorsDb);
        await RecreateAsync(admin, LedgerDb);
        await ExecAsync(Cs(admin, LedgerDb), await File.ReadAllTextAsync(Path.Combine(repo, "NiftySignal.PaperEngineV2.Data", "Sql", "pev2-schema.idempotent.sql")));
    }

    /// <summary>Binary copy of the destination table's columns, so every stored field (all five depth levels, original ids) arrives byte for byte.</summary>
    static async Task CopyAsync(string sourceCs, string targetCs, string sourceTable, string targetTable, string where, string order)
    {
        await using var target = new NpgsqlConnection(targetCs);
        await target.OpenAsync();
        var columns = new List<string>();
        await using (var c = new NpgsqlCommand("SELECT column_name FROM information_schema.columns WHERE table_schema = 'public' AND table_name = @t ORDER BY ordinal_position", target))
        {
            c.Parameters.AddWithValue("t", sourceTable);
            await using var r = await c.ExecuteReaderAsync();
            while (await r.ReadAsync()) columns.Add($"\"{r.GetString(0)}\"");
        }

        var list = string.Join(", ", columns);
        await using var from = new NpgsqlConnection(sourceCs);
        await from.OpenAsync();
        await using var export = await from.BeginRawBinaryCopyAsync($"COPY (SELECT {list} FROM {sourceTable} WHERE {where} ORDER BY {order}) TO STDOUT (FORMAT BINARY)");
        await using var import = await target.BeginRawBinaryCopyAsync($"COPY {targetTable} ({list}) FROM STDIN (FORMAT BINARY)");
        await export.CopyToAsync(import);
    }

    static async Task<long> ScalarAsync(string connectionString, string sql)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, c) { CommandTimeout = 900 };
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    // ------------------------------------------------------------------------------------------------ prepare

    static async Task<int> PrepareAsync(DateOnly day, string repo, NpgsqlConnectionStringBuilder source, NpgsqlConnectionStringBuilder admin)
    {
        var from = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), Ist).ToUniversalTime();
        var window = $"\"ReceivedAt\" >= '{from:yyyy-MM-dd HH:mm:ss}+00' AND \"ReceivedAt\" < '{from.AddDays(1):yyyy-MM-dd HH:mm:ss}+00'";

        Console.WriteLine($"Preparing the replay of {day:yyyy-MM-dd}. The source is opened read-only.");
        await RecreateAsync(admin, TickDb);
        await using (var db = new NiftySignalDbContext(new DbContextOptionsBuilder<NiftySignalDbContext>().UseNpgsql(Cs(admin, TickDb)).Options))
            await db.Database.EnsureCreatedAsync();
        await ExecAsync(Cs(admin, TickDb), "CREATE TABLE ticks_all (LIKE ticks)");

        // only the replayed day's instrument master: later days are never visible, and the Observer's prior days come from the history built below
        await CopyAsync(source.ConnectionString, Cs(admin, TickDb), "instruments", "instruments", $"\"AsOfDate\" = date '{day:yyyy-MM-dd}'", "1");
        Console.WriteLine($"instruments copied: {await ScalarAsync(Cs(admin, TickDb), "SELECT count(*) FROM instruments")}");

        var sw = Stopwatch.StartNew();
        await CopyAsync(source.ConnectionString, Cs(admin, TickDb), "ticks", "ticks_all", window, "\"Id\"");
        await ExecAsync(Cs(admin, TickDb), "CREATE UNIQUE INDEX ix_ticks_all_id ON ticks_all (\"Id\")");
        var ticks = await ScalarAsync(Cs(admin, TickDb), "SELECT count(*) FROM ticks_all");
        var deep = await ScalarAsync(Cs(admin, TickDb), "SELECT count(*) FROM ticks_all WHERE bid5_price > 0 OR ask5_price > 0");
        Console.WriteLine($"ticks copied: {ticks} ({deep} with a fifth depth level) in {sw.Elapsed.TotalSeconds:0}s");
        if (ticks == 0) { Console.Error.WriteLine("The source has no tick for that day."); return 1; }

        await RecreateAsync(admin, PriorsDb);
        var observerOptions = new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseNpgsql(Cs(admin, PriorsDb)).Options;
        await using (var observer = new AdaptiveObserverDbContext(observerOptions))
        {
            await observer.Database.MigrateAsync();
            await using var src = new NiftySignalDbContext(new DbContextOptionsBuilder<NiftySignalDbContext>().UseNpgsql(source.ConnectionString).Options);
            using var console = LoggerFactory.Create(b => b.SetMinimumLevel(LogLevel.Information).AddFilter("Microsoft", LogLevel.Warning).AddSimpleConsole(o => o.SingleLine = true));
            var bootstrap = new AdaptiveHistoricalBootstrapService(new AdaptiveSourceTickReader(), console.CreateLogger<AdaptiveHistoricalBootstrapService>());
            sw.Restart();
            Console.WriteLine("Building prior-session history from the source (the production bootstrap); this reads every earlier session.");
            await bootstrap.EnsurePriorSessionsAsync(src, observer, day, default);
            var seeded = await bootstrap.EnsurePriorFixedSessionsAsync(src, observer, day, default);
            Console.WriteLine($"prior history ready: {seeded} fixed-clock day(s) in {sw.Elapsed.TotalSeconds:0}s");
        }

        // empty run databases, so that a Dashboard started before the first run finds everything it reads
        await RecreateRunDatabasesAsync(admin, repo);

        NpgsqlConnection.ClearAllPools();
        Console.WriteLine("PREPARED. Start the replay Dashboard or the replay stage next.");
        return 0;
    }

    // ------------------------------------------------------------------------------------------------ replay

    static async Task<int> ReplayAsync(DateOnly day, string repo, NpgsqlConnectionStringBuilder admin, string outDir)
    {
        var resume = Env("ADAPTIVE_REPLAY_RESUME", "0") == "1";
        if (resume && Environment.GetEnvironmentVariable("ADAPTIVE_REPLAY_START_IST") is not { Length: > 0 })
        {
            Console.Error.WriteLine("A resumed replay needs ADAPTIVE_REPLAY_START_IST (the simulated instant at which the processes come back).");
            return 2;
        }

        DateTimeOffset At(string time) => new DateTimeOffset(day.ToDateTime(TimeOnly.Parse(time)), Ist).ToUniversalTime();
        var start = At(Env("ADAPTIVE_REPLAY_START_IST", "09:14:00"));
        var end = At(Env("ADAPTIVE_REPLAY_END_IST", "15:35:30"));
        var persistLag = TimeSpan.FromMilliseconds(int.Parse(Env("ADAPTIVE_REPLAY_PERSIST_LAG_MS", "250")));
        var dashboard = Env("ADAPTIVE_REPLAY_DASHBOARD", "http://localhost:5210").TrimEnd('/');
        if (!new Uri(dashboard).IsLoopback) { Console.Error.WriteLine("ADAPTIVE_REPLAY_DASHBOARD must be a loopback address."); return 2; }
        var tickCs = Cs(admin, TickDb);

        if (!resume)
        {
            await ExecAsync(tickCs, "TRUNCATE ticks");
            await ExecAsync(tickCs, "DROP TABLE IF EXISTS replay_clock");      // the Dashboard must not run on the previous run's time over this run's data
            await RecreateRunDatabasesAsync(admin, repo);
        }

        var ids = new List<long>(); var received = new List<DateTimeOffset>();
        await using (var c = new NpgsqlConnection(tickCs))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT \"Id\", \"ReceivedAt\" FROM ticks_all ORDER BY \"Id\"", c) { CommandTimeout = 900 };
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) { ids.Add(r.GetInt64(0)); received.Add(r.GetFieldValue<DateTimeOffset>(1)); }
        }

        if (ids.Count == 0) { Console.Error.WriteLine("No prepared ticks: run the replay-prepare stage first."); return 1; }

        // the feeder: strictly in id order (the order live ingestion assigned), never a row before its own receive time plus the persistence lag
        var cursor = 0;
        var visible = resume ? await ScalarAsync(tickCs, "SELECT coalesce(max(\"Id\"), 0) FROM ticks") : 0L;
        while (cursor < ids.Count && ids[cursor] <= visible) cursor++;
        DashboardPushClient? push = null;                    // set once the run starts: the ticks loaded before the start are only read from the database, as after a Dashboard restart
        async Task FeedAsync(DateTimeOffset now, CancellationToken ct)
        {
            var next = cursor;
            while (next < ids.Count && received[next] <= now - persistLag) next++;
            if (next == cursor) return;
            await using var c = new NpgsqlConnection(tickCs);
            await c.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand("INSERT INTO ticks SELECT * FROM ticks_all WHERE \"Id\" > @a AND \"Id\" <= @b ORDER BY \"Id\"", c) { CommandTimeout = 900 };
            cmd.Parameters.AddWithValue("a", visible); cmd.Parameters.AddWithValue("b", ids[next - 1]);
            await cmd.ExecuteNonQueryAsync(ct);
            var after = visible;
            visible = ids[next - 1]; cursor = next;
            if (push is null) return;
            // the Host's live-quote push, repeated here: each tick that has just become visible, through the production client
            await using var source = new NiftySignalDbContext(new DbContextOptionsBuilder<NiftySignalDbContext>().UseNpgsql(tickCs).Options);
            var upTo = visible;
            foreach (var tick in await source.Ticks.AsNoTracking().Where(t => t.Id > after && t.Id <= upTo).OrderBy(t => t.Id).ToListAsync(ct))
                await push.PushTickAsync(tick, ct);
        }

        Console.WriteLine($"Loading ticks recorded before {start.ToOffset(Ist):HH:mm:ss} IST ...");
        await FeedAsync(start, default);

        var runDir = Path.GetFullPath(Path.Combine(outDir, "replay", $"{day:yyyyMMdd}-{DateTime.Now:yyyyMMdd-HHmmss}"));
        Directory.CreateDirectory(Path.Combine(runDir, "logs"));
        Serilog.ILogger FileLog(string name) => new LoggerConfiguration().MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft", Serilog.Events.LogEventLevel.Warning).MinimumLevel.Override("System", Serilog.Events.LogEventLevel.Warning)
            .WriteTo.File(Path.Combine(runDir, "logs", $"niftysignal-{name}-.log"), rollingInterval: RollingInterval.Day)
            .WriteTo.Console(restrictedToMinimumLevel: Serilog.Events.LogEventLevel.Warning)
            .CreateLogger();

        var shift = DateTimeOffset.UtcNow - start;
        var clock = new ReplayClock(shift);
        // published for the Dashboard's replay mode
        await ExecAsync(tickCs, "CREATE TABLE IF NOT EXISTS replay_clock (id int PRIMARY KEY, shift_ticks bigint NOT NULL, published_utc timestamptz NOT NULL)");
        await ExecAsync(tickCs, $"INSERT INTO replay_clock VALUES (1, {shift.Ticks}, now()) ON CONFLICT (id) DO UPDATE SET shift_ticks = EXCLUDED.shift_ticks, published_utc = EXCLUDED.published_utc");
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

        // ---- production Observer (production registration and configuration file; Top-5 on, as the day recorded five levels)
        var observerConfig = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(repo, "NiftySignal.Observer", "appsettings.json"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:NiftySignalDb"] = tickCs,
                ["Adaptive:Top5Microstructure:Enabled"] = "true",
                ["Adaptive:Top5Microstructure:OptionsEnabled"] = "true",
                ["DashboardPush:HubUrl"] = dashboard + "/hubs/market-data",
            }).Build();
        using var observerLog = new SerilogLoggerFactory(FileLog("observer"), dispose: true);
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(observerLog);
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.Configure<PricingOptions>(observerConfig.GetSection(PricingOptions.SectionName));
        services.AddDbContext<NiftySignalDbContext>(o => o.UseNpgsql(tickCs));
        services.AddAdaptiveObserverDatabase(observerConfig);
        services.AddAdaptiveObserver(observerConfig);
        services.AddSingleton<AdaptiveObserverWorker>();
        await using var provider = services.BuildServiceProvider();
        var worker = provider.GetRequiredService<AdaptiveObserverWorker>();
        worker.MarkHistoricalBootstrapDone(day);                 // built by replay-prepare
        var observerLogger = observerLog.CreateLogger("MarketReplay.Observer");
        observerLogger.LogInformation("REPLAY of {Day} from {Start:O}; simulated clock; Top-5 futures and options on.", day, start);

        long? sessionId = null;
        async Task ObserverLoopAsync()
        {
            AdaptiveObserverWorker.LiveState? live = null;
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var now = clock.GetUtcNow();
                    if (now >= At("15:35:00"))                  // the production hard close
                    {
                        if (live is not null) { await worker.CloseCurrentSessionAsync(live, stop.Token); live = null; observerLogger.LogInformation("Session closed."); }
                        return;
                    }

                    if (now < At("09:15:00")) { await Task.Delay(1000, stop.Token); continue; }
                    if (live is null)
                    {
                        live = await worker.TryStartOrRecoverAsync(day, now, stop.Token);
                        if (live is null) { await Task.Delay(1000, stop.Token); continue; }
                        sessionId = live.Context.Session.Id;
                    }

                    await worker.PollLiveAsync(live, now, stop.Token);
                    await Task.Delay(250, stop.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    observerLogger.LogError(ex, "Adaptive observer live processing failed; discarding in-memory state and forcing deterministic recovery.");
                    live = null;
                    await Task.Delay(1000, CancellationToken.None);
                }
            }
        }

        // ---- production Execution service worker (production configuration file and strategy files)
        var executionDir = Path.Combine(repo, "NiftySignal.ExecutionService");
        var executionConfig = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(executionDir, "appsettings.json"))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:NiftySignalDb"] = tickCs,
                ["ConnectionStrings:TradingPaperLive"] = Cs(admin, LedgerDb),
                ["Execution:Enabled"] = "true",
                ["Execution:StrategyDirectory"] = Path.Combine(repo, "paper-engine-v2-strategies", "execution-service"),
            }).Build();
        using var executionLog = new SerilogLoggerFactory(FileLog("execution"), dispose: true);
        var telegram = new LocalTelegram(Path.Combine(runDir, "telegram-stub.txt"));
        var execution = new ExecutionWorker(ExecutionServiceOptions.Bind(executionConfig), executionConfig, telegram, clock, executionLog.CreateLogger<ExecutionWorker>());

        var pushClient = provider.GetRequiredService<DashboardPushClient>();     // also carries the Observer's completed-bar notifications; connects in the background and retries
        await pushClient.StartAsync(stop.Token);
        push = pushClient;
        await execution.StartAsync(stop.Token);
        var feeding = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try { await FeedAsync(clock.GetUtcNow(), stop.Token); await Task.Delay(100, stop.Token); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (Exception ex) { observerLogger.LogError(ex, "Replay feeder insert failed; retried."); await Task.Delay(1000, CancellationToken.None); }
            }
        });
        var observing = Task.Run(ObserverLoopAsync);

        Console.WriteLine($"REPLAY RUNNING at 1x. Logs: {runDir}");
        Console.WriteLine("Ctrl+C stops gracefully. Closing this window is an abrupt stop (resume with ADAPTIVE_REPLAY_RESUME=1).");
        var observerCs = Cs(admin, AdaptiveObserverDbContext.DatabaseName);
        var shownBar = 0; long? jobId = null; var exit = 0;
        while (!stop.IsCancellationRequested && clock.GetUtcNow() < end)
        {
            try { await Task.Delay(5000, stop.Token); } catch (OperationCanceledException) { break; }
            if (execution.ExecuteTask is { IsCompleted: true } done)
            {
                Console.Error.WriteLine($"The Execution service stopped: {done.Exception?.GetBaseException().Message ?? "it returned"}. See the execution log.");
                exit = 1; break;
            }

            if (observing.IsFaulted) { Console.Error.WriteLine($"The Observer loop failed: {observing.Exception!.GetBaseException().Message}"); exit = 1; break; }
            var bars = 0; var status = "no session yet";
            try
            {
                await using var db = new AdaptiveObserverDbContext(new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseNpgsql(observerCs).Options);
                if (sessionId is { } id)
                {
                    bars = await db.FutureBars.Where(x => x.SessionId == id).Select(x => (int?)x.BarSeq).MaxAsync() ?? 0;
                    status = (await db.Runtime.AsNoTracking().Where(x => x.SessionId == id).Select(x => x.RuntimeStatus).FirstOrDefaultAsync()).ToString();
                    // one pinned-view job whose target follows the newest completed bar: the same link, refreshed, shows the grids at that bar
                    if (bars > shownBar)
                    {
                        var job = jobId is { } known ? await db.ScreenshotJobs.SingleAsync(x => x.Id == known) : await db.ScreenshotJobs.FirstOrDefaultAsync(x => x.SessionId == id && x.Kind == AdaptiveScreenshotKind.Initialization);
                        var first = job is null;
                        if (job is null) db.ScreenshotJobs.Add(job = new AdaptiveScreenshotJobRow { SessionId = id, TradeDate = day, Kind = AdaptiveScreenshotKind.Initialization, Status = AdaptiveScreenshotStatus.Sent, CreatedAtUtc = clock.GetUtcNow(), NextAttemptUtc = clock.GetUtcNow() });
                        job.TargetBarSeq = bars; job.TriggeredAtUtc = clock.GetUtcNow();
                        await db.SaveChangesAsync();
                        jobId = job.Id; shownBar = bars;
                        if (first) Console.WriteLine($"PINNED VIEW (refresh for the newest bar): {dashboard}/adaptive-screenshot/{job.Id}");
                    }
                }
            }
            catch (Exception ex) { Console.Error.WriteLine($"status read failed: {ex.Message}"); }

            Console.WriteLine($"sim {clock.GetUtcNow().ToOffset(Ist):HH:mm:ss}  ticks {cursor}/{ids.Count}  bars {bars}  observer {status}  local telegram messages {telegram.Count}");
        }

        stop.Cancel();
        await Task.WhenAll(feeding, observing.ContinueWith(_ => { }));
        await execution.StopAsync(CancellationToken.None);
        Console.WriteLine($"REPLAY STOPPED at sim {clock.GetUtcNow().ToOffset(Ist):HH:mm:ss}. Logs: {runDir}");
        return exit;
    }
}
