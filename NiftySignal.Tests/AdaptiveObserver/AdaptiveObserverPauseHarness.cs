using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Domain.Configuration;
using NiftySignal.Domain.Entities;
using NiftySignal.Domain.Enums;
using NiftySignal.Domain.ValueObjects;
using NiftySignal.Host;
using NiftySignal.Persistence;
using NiftySignal.Pricing;
using Xunit.Abstractions;

namespace NiftySignal.Tests.AdaptiveObserver;

/// <summary>
/// The live Observer on a real PostgreSQL server (both the tick source and the observer database, each disposable), fed incrementally as the Host feeds it: before every poll the rows received up to the simulated
/// instant are committed. Synthetic data. Uses only members that exist in release b2cfa74, so the same file measures the old and the new build on identical input.
/// </summary>
internal sealed class PauseWorld : IAsyncDisposable
{
    public static readonly DateOnly Day = new(2026, 9, 25);
    static readonly DateOnly Expiry = Day.AddDays(4);
    public static readonly DateTimeOffset At0 = new(2026, 9, 25, 4, 0, 0, TimeSpan.Zero);

    TempAdaptiveDatabase _source = null!, _observer = null!;
    DateTimeOffset _visibleThrough = DateTimeOffset.MinValue;
    public int Seconds { get; private set; }
    public long TickRows { get; private set; }
    public readonly Probe Probe = new();

    internal static List<ObserverOptionInstrument> Chain() =>Enumerable.Range(0, 9).SelectMany(k => new[] { OptionType.Call, OptionType.Put }
        .Select(side => new ObserverOptionInstrument((side == OptionType.Call ? "C" : "P") + k, "OPT" + k, side, 22800 + 50 * k, Expiry, 65))).ToList();

    public static AdaptiveObserverSessionContext Context(int baseVolume = 450)
    {
        var c = AdaptiveWeak2ObservationServiceTests.Context();
        c.Session.RiskFreeRate = .065;
        c.Session.AtmRuleVersion = AtmCenterRules.SpotV1Version;
        c.Session.WeeklyOptionExpiry = Expiry;
        c.Session.BaseBarVolume = baseVolume; c.Session.RollingWindowBars = 10; c.Session.LotSize = 65; c.Session.StrongThreshold = .2;
        c.Session.OptionUniverseJson = JsonSerializer.Serialize(Chain());
        return c with { Definition = c.Definition with { BaseBarVolume = baseVolume }, Options = Chain(), WeeklyOptionExpiry = Expiry };
    }

    internal static IEnumerable<Tick> Ticks(int seconds, int optionRate)
    {
        var random = new Random(11);
        var volume = new Dictionary<string, long>();
        long id = 1;
        MarketDepth Depth(decimal mid)
        {
            long Q() => 10 + random.Next(200);
            return new(mid - .5m, Q(), mid - .55m, Q(), mid - .6m, Q(), mid - .65m, Q(), mid - .7m, Q(), mid + .5m, Q(), mid + .55m, Q(), mid + .6m, Q(), mid + .65m, Q(), mid + .7m, Q());
        }

        for (var second = 0; second < seconds; second++)
        {
            var spot = 22920 + 120 * Math.Sin(second / 240.0) + random.Next(-6, 7);
            var rows = new List<Tick>();
            void Add(string token, int offsetMs, decimal price, long traded, MarketDepth? depth)
            {
                volume[token] = volume.GetValueOrDefault(token, 1000) + traded;
                rows.Add(new Tick
                {
                    Token = token, Exchange = token == "NIFTYSPOT" ? Exchange.Nse : Exchange.Nfo, ExchangeTimestamp = At0.AddSeconds(second), ReceivedAt = At0.AddSeconds(second).AddMilliseconds(offsetMs),
                    LastPrice = price, Volume = volume[token], OpenInterest = 100000 + random.Next(500), Depth = depth,
                });
            }

            Add("NIFTYSPOT", random.Next(0, 900), (decimal)spot, 0, null);
            for (var step = 0; step < optionRate; step++)
                foreach (var option in Chain())
                {
                    if (second > 0 && random.Next(3) == 0) continue;
                    var model = AdaptiveResearchPricing.Price(option.OptionType, spot + 10, option.Strike, TimeToExpiry.YearsUntilExpiry(Expiry, At0.AddSeconds(second)), .065, .18);
                    var price = Math.Max(1m, Math.Round((decimal)model * 20) / 20 + random.Next(-2, 3) * .05m);
                    Add(option.Token, step * 900 / optionRate + random.Next(0, 900 / optionRate), price, random.Next(0, 40), Depth(price));
                }

            var future = Math.Round((decimal)spot + 10 + random.Next(-3, 4));
            Add("FUT", random.Next(0, 900), future, second % 17 == 5 ? 370 : random.Next(0, 90), Depth(future));
            // Identity follows receive order, as one writer produces it.
            foreach (var row in rows.OrderBy(r => r.ReceivedAt))
                yield return new Tick { Id = id++, Token = row.Token, Exchange = row.Exchange, ExchangeTimestamp = row.ExchangeTimestamp, ReceivedAt = row.ReceivedAt, LastPrice = row.LastPrice, Volume = row.Volume, OpenInterest = row.OpenInterest, Depth = row.Depth };
        }
    }

    public static async Task<PauseWorld> CreateAsync(int seconds, int optionRate)
    {
        var world = new PauseWorld { Seconds = seconds };
        world._source = await TempAdaptiveDatabase.CreateAsync("niftysignal_pause_src_test_");
        await using (var source = world.Source())
        {
            await source.Database.EnsureCreatedAsync();
            source.Instruments.Add(new Instrument { Token = "NIFTYSPOT", Exchange = Exchange.Nse, TradingSymbol = "Nifty 50", InstrumentType = InstrumentType.Index, Underlying = "NIFTY", AsOfDate = Day });
            await source.SaveChangesAsync();
        }

        foreach (var chunk in Ticks(seconds, optionRate).Chunk(5000))
        {
            await using var source = world.Source();
            source.ChangeTracker.AutoDetectChangesEnabled = false;
            source.Ticks.AddRange(chunk);
            await source.SaveChangesAsync();
            world.TickRows += chunk.Length;
        }

        await world._source.ExecAsync("CREATE TABLE staged_ticks AS TABLE ticks; TRUNCATE ticks; CREATE INDEX ON staged_ticks (\"ReceivedAt\"); ANALYZE staged_ticks;");
        world._observer = await TempAdaptiveDatabase.CreateAsync("niftysignal_pause_obs_test_");
        await world._observer.MigrateAsync();
        await using (var db = world.Observer())
        {
            var context = Context();
            db.Sessions.Add(context.Session);
            await db.SaveChangesAsync();
            db.Runtime.Add(new AdaptiveObserverRuntimeRow { SessionId = context.Session.Id, LastHeartbeatUtc = At0 });
            await db.SaveChangesAsync();
        }

        return world;
    }

    /// <summary>Commits the rows received up to the instant, as the Host's flush would have.</summary>
    public async Task FeedThroughAsync(DateTimeOffset through)
    {
        if (through <= _visibleThrough) return;
        await _source.ExecAsync(FormattableString.Invariant(
            $"INSERT INTO ticks SELECT * FROM staged_ticks WHERE \"ReceivedAt\" > '{(_visibleThrough == DateTimeOffset.MinValue ? At0.AddDays(-1) : _visibleThrough):O}' AND \"ReceivedAt\" <= '{through:O}' ORDER BY \"Id\""));
        _visibleThrough = through;
    }

    static string Pooled(string connection) => new Npgsql.NpgsqlConnectionStringBuilder(connection) { Pooling = true }.ConnectionString;

    public NiftySignalDbContext Source() => new(new DbContextOptionsBuilder<NiftySignalDbContext>().UseNpgsql(Pooled(_source.ConnectionString)).AddInterceptors(Probe.SourceReads).Options);

    public AdaptiveObserverDbContext Observer() => new(new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseNpgsql(Pooled(_observer.ConnectionString)).AddInterceptors(Probe.Heartbeats, Probe.ObserverReads).Options);

    public ServiceProvider Host(ILoggerProvider? log = null, bool checkpoints = true)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => { b.SetMinimumLevel(LogLevel.Information); if (log is not null) b.AddProvider(log); });
        services.AddScoped(_ => Source());
        services.AddScoped(_ => Observer());
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new AdaptiveRecoveryOptions { CheckpointsEnabled = checkpoints, CheckpointIntervalSeconds = 0, CheckpointRetention = 3, LiveReadBatchSize = 20000, ReadWindowSeconds = 20, TimeLimitSeconds = 900 }));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new Top5MicrostructureOptions { Enabled = true, OptionsEnabled = true }));
        services.AddSingleton(Microsoft.Extensions.Options.Options.Create(new DashboardPushOptions { HubUrl = "http://127.0.0.1:1/hub" }));
        services.AddSingleton<IOptionsMonitor<PricingOptions>>(new Pricing());
        services.AddSingleton<AdaptiveSourceTickReader>();
        services.AddSingleton<AdaptiveDepthTickReader>();
        services.AddSingleton<FuturesDepth5Gateway>();
        services.AddSingleton<AdaptiveHistoricalBootstrapService>();
        services.AddSingleton(sp => new AdaptiveSessionCoordinator(sp.GetRequiredService<AdaptiveSourceTickReader>(), sp.GetRequiredService<IOptionsMonitor<PricingOptions>>(),
            sp.GetRequiredService<ILogger<AdaptiveSessionCoordinator>>()));
        services.AddSingleton<AdaptiveObserverPersistence>();
        services.AddSingleton<AdaptiveSupplementalPersistence>();
        services.AddSingleton<AdaptiveSessionSupplementalService>();
        services.AddSingleton<AdaptiveWeak2ObservationService>();
        services.AddSingleton<AdaptiveCheckpointStore>();
        services.AddSingleton<AdaptiveStateRecoveryService>();
        services.AddSingleton<AdaptiveEndedSessionRecoveryService>();
        services.AddSingleton<DashboardPushClient>();
        services.AddSingleton<AdaptiveObserverWorker>();
        return services.BuildServiceProvider();
    }

    sealed class Pricing : IOptionsMonitor<PricingOptions>
    {
        public PricingOptions CurrentValue { get; } = new() { RiskFreeRate = .065 };
        public PricingOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PricingOptions, string?> listener) => null;
    }

    public async Task<AdaptiveObserverWorker.LiveState> StartAsync(ServiceProvider host, DateTimeOffset through)
    {
        await FeedThroughAsync(through);
        await using var source = Source();
        await using var db = Observer();
        var result = await host.GetRequiredService<AdaptiveStateRecoveryService>().RecoverAsync(source, db, Context(), through, default);
        var live = new AdaptiveObserverWorker.LiveState(Context(), result);
        // As the worker does after every start and recovery: publish the persisted bars that have no publication yet.
        await AdaptiveBarPublisher.PublishMissingAsync(db, live.Context.Session.Id, live.PaperVerifiedCapBeforeBar, through, default);
        return live;
    }

    /// <summary>Every persisted market row, without surrogate keys and write instants, as one hash and row count per table.</summary>
    public async Task<SortedDictionary<string, string>> FingerprintAsync()
    {
        await using var db = Observer();
        static bool Volatile(System.Reflection.PropertyInfo p) => p.Name == "Id" || (p.PropertyType == typeof(DateTimeOffset) || p.PropertyType == typeof(DateTimeOffset?))
            && new[] { "Created", "Computed", "Attested", "Verified", "Published", "Recorded", "Updated", "Persisted", "Occurred", "Detected" }.Any(p.Name.Contains);
        static async Task<string> Rows<T>(IQueryable<T> query) where T : class
        {
            var properties = typeof(T).GetProperties().Where(p => !Volatile(p)).OrderBy(p => p.Name).ToArray();
            var lines = (await query.AsNoTracking().ToListAsync())
                .Select(row => string.Join('|', properties.Select(p => $"{p.Name}={JsonSerializer.Serialize(p.GetValue(row))}"))).Order(StringComparer.Ordinal).ToList();
            return $"{lines.Count} rows, {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', lines))))}";
        }

        return new()
        {
            ["bars"] = await Rows(db.FutureBars), ["rolling"] = await Rows(db.RollingStates), ["bands"] = await Rows(db.OptionBandBars), ["residuals"] = await Rows(db.OptionResidualBars),
            ["futures"] = await Rows(db.FuturesSupplemental), ["basis"] = await Rows(db.BasisSupplemental), ["options"] = await Rows(db.OptionsSupplemental),
            ["strikes"] = await Rows(db.OptionStrikeBars), ["closeAtm"] = await Rows(db.BarCloseAtm), ["depth5"] = await Rows(db.FuturesDepth5), ["optionsDepth5"] = await Rows(db.OptionsDepth5),
            ["observations"] = await Rows(db.Weak2Observations), ["anchors"] = await Rows(db.ResidualAnchorComponents), ["publications"] = await Rows(db.BarPublications),
        };
    }

    public async ValueTask DisposeAsync()
    {
        Npgsql.NpgsqlConnection.ClearAllPools();
        if (_observer is not null) await _observer.DisposeAsync();
        if (_source is not null) await _source.DisposeAsync();
    }
}

/// <summary>Wall-clock instants of every committed runtime-row write, and the queries against both databases.</summary>
internal sealed class Probe
{
    public readonly Reads SourceReads = new();
    public readonly Reads ObserverReads = new();
    public readonly Beats Heartbeats = new();

    internal sealed class Reads : DbCommandInterceptor
    {
        public readonly ConcurrentQueue<double> Milliseconds = new();
        /// <summary>Called before a source query runs; may delay or throw.</summary>
        public Func<DbCommand, CancellationToken, Task>? Before { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (Before is { } before) await before(command, ct);
            return result;
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData data, DbDataReader result, CancellationToken ct = default)
        {
            Milliseconds.Enqueue(data.Duration.TotalMilliseconds);
            return ValueTask.FromResult(result);
        }

        /// <summary>An option-tick batch of the observation service (its batch size is 10,000).</summary>
        public static bool IsObservationBatch(DbCommand command) => command.Parameters.Cast<DbParameter>().Any(p => p.Value is int and 10000);
    }

    internal sealed record Beat(long Stamp, DateTimeOffset Heartbeat, DateTimeOffset? Processed, AdaptiveRuntimeStatus Status, int? LastBar);

    internal sealed class Beats : SaveChangesInterceptor
    {
        public readonly ConcurrentQueue<Beat> Written = new();
        Beat? _saving;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            var row = data.Context!.ChangeTracker.Entries<AdaptiveObserverRuntimeRow>().FirstOrDefault(e => e.State == EntityState.Modified)?.Entity;
            _saving = row is null ? null : new Beat(0, row.LastHeartbeatUtc, row.LastProcessedSourceAvailableAtUtc, row.RuntimeStatus, row.LastCompletedBarSeq);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken ct = default)
        {
            if (_saving is { } beat) Written.Enqueue(beat with { Stamp = Stopwatch.GetTimestamp() });
            _saving = null;
            return ValueTask.FromResult(result);
        }

        /// <summary>Longest wall-clock time without a committed runtime write between the two instants.</summary>
        public double LongestSilenceMs(long from, long to)
        {
            var longest = 0d; var previous = from;
            foreach (var beat in Written.Where(b => b.Stamp >= from && b.Stamp <= to))
            {
                longest = Math.Max(longest, Stopwatch.GetElapsedTime(previous, beat.Stamp).TotalMilliseconds);
                previous = beat.Stamp;
            }

            return Math.Max(longest, Stopwatch.GetElapsedTime(previous, to).TotalMilliseconds);
        }
    }
}

[Collection("adaptive-postgres")]
public sealed class AdaptiveObserverPauseMeasurementTests(ITestOutputHelper output)
{
    /// <summary>Live polling through a whole synthetic session, then a late restart. Writes its measurements and the persisted fingerprint to NSE_PAUSE_OUT when set.</summary>
    [PgMigrationFact]
    public async Task LiveSessionThenLateRestart_Measured()
    {
        int Setting(string name, int fallback) => int.TryParse(Environment.GetEnvironmentVariable(name), out var v) ? v : fallback;
        var seconds = Setting("NSE_PAUSE_SECONDS", 600);
        var rate = Setting("NSE_PAUSE_OPTION_RATE", 2);
        var step = Setting("NSE_PAUSE_POLL_SECONDS", 1);
        var delay = Setting("NSE_PAUSE_DELAY_MS", 0);                 // added to every observation batch query, to stand for a slower server
        Func<DbCommand, CancellationToken, Task> slow = async (command, ct) => { if (delay > 0 && Probe.Reads.IsObservationBatch(command)) await Task.Delay(delay, ct); };
        // time spent in observation processing of each completed bar (that is where a finalization happens)
        var finalizations = new ConcurrentQueue<double>();
        _ = AdaptiveLiveTelemetry.Source.Name;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source == AdaptiveLiveTelemetry.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => { if (activity.OperationName == "bar.observations") finalizations.Enqueue(activity.Duration.TotalMilliseconds); },
        };
        ActivitySource.AddActivityListener(listener);
        var report = new StringBuilder();
        void Line(FormattableString text) { var line = FormattableString.Invariant(text); output.WriteLine(line); report.AppendLine(line); }

        await using var world = await PauseWorld.CreateAsync(seconds, rate);
        Line($"input: {world.TickRows} ticks, {seconds} simulated seconds, option rate {rate}, poll step {step} s, added delay per observation batch {delay} ms");
        world.Probe.SourceReads.Before = slow;
        var end = PauseWorld.At0.AddSeconds(seconds + 5);
        var process = Process.GetCurrentProcess();
        long peakHeap = 0;
        await using (var host = world.Host())
        {
            var live = await world.StartAsync(host, PauseWorld.At0.AddSeconds(20));
            var worker = host.GetRequiredService<AdaptiveObserverWorker>();
            var polls = new List<double>();
            double silence = 0;
            var sourceBefore = world.Probe.SourceReads.Milliseconds.Count;
            var observerBefore = world.Probe.ObserverReads.Milliseconds.Count;
            for (var second = 20 + step; second <= seconds + 5; second += step)
            {
                var now = PauseWorld.At0.AddSeconds(second);
                await world.FeedThroughAsync(now);
                var from = Stopwatch.GetTimestamp();
                await worker.PollLiveAsync(live, now, default);
                var to = Stopwatch.GetTimestamp();
                polls.Add(Stopwatch.GetElapsedTime(from, to).TotalMilliseconds);
                if (Stopwatch.GetElapsedTime(from, to).TotalMilliseconds > 1000) silence = Math.Max(silence, world.Probe.Heartbeats.LongestSilenceMs(from, to));
                peakHeap = Math.Max(peakHeap, GC.GetTotalMemory(false));
            }

            polls.Sort();
            Line($"live: {polls.Count} polls, median {polls[polls.Count / 2]:0} ms, p99 {polls[(int)(polls.Count * .99)]:0} ms, longest {polls[^1]:0} ms; longest heartbeat silence inside a poll over 1 s: {silence:0} ms");
            Line($"live: source queries {world.Probe.SourceReads.Milliseconds.Count - sourceBefore}, observer queries {world.Probe.ObserverReads.Milliseconds.Count - observerBefore}, total source query time {world.Probe.SourceReads.Milliseconds.Skip(sourceBefore).Sum():0} ms");
            var queries = world.Probe.SourceReads.Milliseconds.Skip(sourceBefore).OrderBy(x => x).ToList();
            Line($"live: source query execution median {queries[queries.Count / 2]:0.00} ms, p99 {queries[(int)(queries.Count * .99)]:0.00} ms, longest {queries[^1]:0} ms (an added delay is included in these times)");
            var durations = finalizations.OrderByDescending(x => x).ToList();
            Line($"live: observation processing per completed bar: {durations.Count} bars, longest {durations.FirstOrDefault():0} ms, 5th longest {durations.Skip(4).FirstOrDefault():0} ms, total {durations.Sum():0} ms");
            Line($"live: polls over 2 s: {polls.Count(x => x > 2000)}, over 5 s: {polls.Count(x => x > 5000)}, over 30 s: {polls.Count(x => x > 30000)}");
            Line($"live: peak managed heap {peakHeap / 1048576.0:0} MB, peak observation cache {host.GetRequiredService<AdaptiveWeak2ObservationService>().PeakCachedTicks} ticks, largest pending {live.PeakPendingRows}");
        }

        await using (var db = world.Observer())
        {
            var statuses = await db.Weak2Observations.AsNoTracking().GroupBy(x => x.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
            Line($"persisted: {await db.FutureBars.CountAsync()} bars; observations {string.Join(", ", statuses.Select(s => $"{s.Key}={s.Count}"))}");
        }

        foreach (var (table, print) in await world.FingerprintAsync()) Line($"fingerprint {table}: {print}");

        // A restart at the end of the session, as a new process: checkpoint, replay and the full observation verification.
        await using (var host = world.Host())
        {
            var batches = 0;
            world.Probe.SourceReads.Before = (command, ct) => { if (Probe.Reads.IsObservationBatch(command)) batches++; return slow(command, ct); };
            var from = Stopwatch.GetTimestamp();
            await world.StartAsync(host, end);
            var to = Stopwatch.GetTimestamp();
            world.Probe.SourceReads.Before = null;
            Line($"late restart: {Stopwatch.GetElapsedTime(from, to).TotalMilliseconds:0} ms, {batches} observation batches, longest heartbeat silence {world.Probe.Heartbeats.LongestSilenceMs(from, to):0} ms");
        }

        process.Refresh();
        Line($"process peak working set {process.PeakWorkingSet64 / 1048576.0:0} MB (includes data generation)");
        if (Environment.GetEnvironmentVariable("NSE_PAUSE_OUT") is { Length: > 0 } path) await File.WriteAllTextAsync(path, report.ToString());
    }
}
