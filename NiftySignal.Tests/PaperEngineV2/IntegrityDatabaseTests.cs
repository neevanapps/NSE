using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Domain.Entities;
using NiftySignal.Domain.Enums;
using NiftySignal.ExecutionService;
using NiftySignal.Persistence;
using NiftySignal.Tests.AdaptiveObserver;
using Xunit.Abstractions;

namespace NiftySignal.Tests.PaperEngineV2;

/// <summary>
/// The integrity gate's database reads on a REAL PostgreSQL server, each test in its own disposable database on the scratch cluster named by <see cref="AdaptivePg.Variable"/>.
/// The usual local ports of the research (5432) and production (5433) clusters are refused outright: these tests create and drop databases and a login role.
/// </summary>
public sealed class ScratchPgFactAttribute : FactAttribute
{
    public const string BenchVariable = "NSE_INTEGRITY_BENCH_DIR";

    public ScratchPgFactAttribute(bool needsRecordedTicks = false)
    {
        if (!AdaptivePg.Available) Skip = $"{AdaptivePg.Variable} is not set: the scratch PostgreSQL integrity tests are skipped.";
        else if (needsRecordedTicks && Environment.GetEnvironmentVariable(BenchVariable) is not { Length: > 0 }) Skip = $"{BenchVariable} is not set: the recorded-session benchmark is skipped.";
    }
}

[Collection("PostgresTradingTests")]
public class IntegrityDatabaseTests(ITestOutputHelper output)
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);

    static async Task<TempAdaptiveDatabase> CreateAsync()
    {
        var port = new NpgsqlConnectionStringBuilder(AdaptivePg.Maintenance!).Port;
        if (port is 5432 or 5433) throw new InvalidOperationException($"refusing port {port}: use a separate scratch cluster");
        var temp = await TempAdaptiveDatabase.CreateAsync("niftysignal_integrity_test_");
        await using var db = new NiftySignalDbContext(Options(temp.ConnectionString));
        db.Database.SetCommandTimeout(0);
        await db.Database.MigrateAsync();
        return temp;
    }

    static DbContextOptions<NiftySignalDbContext> Options(string connection, params IInterceptor[] interceptors) =>
        new DbContextOptionsBuilder<NiftySignalDbContext>().UseNpgsql(connection).AddInterceptors(interceptors).Options;

    static async Task SqlAsync(string connection, string sql)
    {
        await using var c = new NpgsqlConnection(connection);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync();
    }

    static async Task<object?> ScalarAsync(string connection, string sql)
    {
        await using var c = new NpgsqlConnection(connection);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand(sql, c) { CommandTimeout = 0 };
        return await command.ExecuteScalarAsync();
    }

    /// <summary>The Observer's session row lives in memory: only the source database is under test.</summary>
    static async Task<DbContextOptions<AdaptiveObserverDbContext>> ObserverAsync(DateOnly date, string future, IReadOnlyList<ObserverOptionInstrument> universe, DateOnly expiry)
    {
        var options = new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        var open = new DateTimeOffset(date.ToDateTime(new TimeOnly(9, 15)), Ist).ToUniversalTime();
        await using var db = new AdaptiveObserverDbContext(options);
        db.Sessions.Add(new AdaptiveSessionStateRow
        {
            Id = 1, TradeDate = date, ModelVersion = AdaptiveFixedClockV1.ModelVersion, FutureToken = future, FutureSymbol = "FUT", WeeklyOptionExpiry = expiry,
            OptionUniverseJson = JsonSerializer.Serialize(universe), FutureExpiry = expiry, SourceBranch = "test", SourceCommitSha = "test", EstimatorName = "test",
            BuildUtc = open, OpeningWindowStartUtc = open, OpeningWindowEndUtc = open, CreatedAtUtc = open,
        });
        await db.SaveChangesAsync();
        return options;
    }

    [ScratchPgFact]
    public async Task MissingPermission_AndAnUnavailableDatabase_LeaveIntegrityUnknown_ButKeepTheReceiptsAlreadyRead()
    {
        await using var temp = await CreateAsync();
        var date = FrameFixtures.Day;
        var now = FrameFixtures.End(0);
        var universe = new[] { new ObserverOptionInstrument("CE26000", "CE26000", OptionType.Call, 26_000, FrameFixtures.Expiry, 65) };
        var observer = await ObserverAsync(date, "FUT", universe, FrameFixtures.Expiry);
        async Task AddTickAsync(long id, string token, DateTimeOffset at)
        {
            await using var db = new NiftySignalDbContext(Options(temp.ConnectionString));
            db.Ticks.Add(new Tick { Id = id, Token = token, Exchange = Exchange.Nfo, ExchangeTimestamp = at.ToUniversalTime(), ReceivedAt = at.ToUniversalTime(), LastPrice = 120m, Volume = id });
            await db.SaveChangesAsync();
        }

        await AddTickAsync(1, "FUT", now.AddSeconds(-20));
        await AddTickAsync(2, "CE26000", now.AddSeconds(-10));
        await using (var db = new NiftySignalDbContext(Options(temp.ConnectionString)))
        {
            db.DataGaps.Add(new DataGap { Id = 1, StartedAt = now.AddMinutes(-2).ToUniversalTime(), Reason = "open" });
            await db.SaveChangesAsync();
        }

        var role = "nse_integrity_test_" + Guid.NewGuid().ToString("N")[..8];
        var password = Guid.NewGuid().ToString("N");
        await SqlAsync(temp.ConnectionString, $"CREATE ROLE {role} LOGIN PASSWORD '{password}'; GRANT SELECT ON instruments, ticks TO {role};");
        try
        {
            var asRole = new NpgsqlConnectionStringBuilder(temp.ConnectionString) { Username = role, Password = password }.ConnectionString;
            var unreachable = new NpgsqlConnectionStringBuilder(asRole) { Port = 1, Timeout = 2 }.ConnectionString;
            var target = asRole;
            var feed = new DbExecutionFeed(() => new AdaptiveObserverDbContext(observer), () => new NiftySignalDbContext(Options(target)), new ExecutionServiceOptions());
            var session = (await feed.ReadSessionAsync(date, default)).Session!;
            await feed.ReadTicksAsync(session, now, default);

            var denied = await feed.ReadIntegrityAsync(session, now.AddMinutes(-5), default);
            Assert.Equal("the recorded disconnections cannot be read", denied.Problem);
            Assert.False(denied.HistoryRead);                   // not queried while the disconnections cannot be read
            Assert.NotEmpty(denied.Receipts);
            Assert.Empty(denied.Disconnects);

            await SqlAsync(temp.ConnectionString, $"GRANT SELECT (\"Id\", \"StartedAt\", \"EndedAt\") ON data_gaps TO {role};");
            var granted = await feed.ReadIntegrityAsync(session, null, default);
            Assert.Null(granted.Problem);
            Assert.Single(granted.Disconnects);
            var rebuilt = await feed.ReadIntegrityAsync(session, now.AddMinutes(-5), default);
            Assert.True(rebuilt.HistoryRead);
            Assert.Equal(2, rebuilt.Receipts.Count);
            Assert.Equal(true, await ScalarAsync(temp.ConnectionString, $"SELECT bool_and(has_column_privilege('{role}', 'data_gaps', c, 'SELECT')) FROM unnest(ARRAY['Id','StartedAt','EndedAt']) c"));
            Assert.Equal(false, await ScalarAsync(temp.ConnectionString, $"SELECT has_table_privilege('{role}', 'data_gaps', 'SELECT') OR has_column_privilege('{role}', 'data_gaps', 'Reason', 'SELECT')"));

            await AddTickAsync(3, "FUT", now.AddSeconds(1));
            await feed.ReadTicksAsync(session, now.AddSeconds(2), default);
            target = unreachable;
            await Assert.ThrowsAnyAsync<Exception>(() => feed.ReadTicksAsync(session, now.AddSeconds(3), default));     // the whole cycle fails, as it did before this change
            var down = await feed.ReadIntegrityAsync(session, now.AddMinutes(-5), default);
            Assert.NotNull(down.Problem);
            Assert.False(down.HistoryRead);
            Assert.Equal([new TickReceipt("FUT", now.AddSeconds(1).ToUniversalTime(), true)], down.Receipts);

            target = asRole;
            var back = await feed.ReadIntegrityAsync(session, now.AddMinutes(-5), default);
            Assert.Null(back.Problem);
            Assert.Equal(3, back.Receipts.Count);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await SqlAsync(temp.ConnectionString, $"DROP OWNED BY {role}; DROP ROLE {role};");
        }
    }

    sealed class PlanCapture : DbCommandInterceptor
    {
        public string? Wanted;
        public readonly StringBuilder Plans = new();

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Wanted is { } title && (command.CommandText.Contains("data_gaps", StringComparison.Ordinal) || command.CommandText.Contains("ticks", StringComparison.Ordinal)))
            {
                await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS) " + command.CommandText, (NpgsqlConnection)command.Connection!) { CommandTimeout = 0 };
                foreach (NpgsqlParameter p in command.Parameters) explain.Parameters.Add(p.Clone());
                Plans.AppendLine($"## {title}").AppendLine("```").AppendLine(command.CommandText).AppendLine();
                await using (var reader = await explain.ExecuteReaderAsync(cancellationToken))
                    while (await reader.ReadAsync(cancellationToken)) Plans.AppendLine(reader.GetString(0));
                Plans.AppendLine("```");
                Wanted = null;
            }

            return result;
        }
    }

    static List<string> Csv(string line)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted && c == '"' && i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
            else if (c == '"') quoted = !quoted;
            else if (c == ',' && !quoted) { fields.Add(field.ToString()); field.Clear(); }
            else field.Append(c);
        }

        fields.Add(field.ToString());
        return fields;
    }

    static (string Future, List<ObserverOptionInstrument> Universe, DateOnly Expiry) RecordedSession(string directory, DateOnly date)
    {
        var lines = File.ReadAllLines(Path.Combine(directory, "adaptive_sessions.csv"));
        var header = Csv(lines[0]);
        var row = lines.Skip(1).Select(Csv).Last(r => r[header.IndexOf("TradeDate")] == date.ToString("yyyy-MM-dd") && AdaptiveFixedClockV1.IsFixedClock(r[header.IndexOf("ModelVersion")]));
        var expiry = DateOnly.ParseExact(row[header.IndexOf("WeeklyOptionExpiry")], "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var universe = JsonSerializer.Deserialize<List<ObserverOptionInstrument>>(row[header.IndexOf("OptionUniverseJson")])!;
        return (row[header.IndexOf("FutureToken")], universe, expiry);
    }

    static async Task LoadAsync(string connection, string file)
    {
        var levels = new[] { "bid", "ask" }.SelectMany(side => Enumerable.Range(1, 5).SelectMany(n => new[] { $"{side}{n}_price", $"{side}{n}_qty" })).ToList();
        var columns = string.Join(", ", levels.Select(c => $"{c} {(c.EndsWith("price", StringComparison.Ordinal) ? "numeric(18,4)" : "bigint")}"));
        await SqlAsync(connection, $"DROP TABLE IF EXISTS bench_stage; CREATE UNLOGGED TABLE bench_stage (id bigint, token text, exchange_at timestamptz, received_at timestamptz, {columns});");
        await using (var c = new NpgsqlConnection(connection))
        {
            await c.OpenAsync();
            using var source = new StreamReader(file);
            var header = await source.ReadLineAsync();
            Assert.Equal("Id,Token,ExchangeTimestamp,ReceivedAt," + string.Join(",", levels), header);
            await using var copy = await c.BeginTextImportAsync("COPY bench_stage FROM STDIN (FORMAT csv)");
            var buffer = new char[1 << 20];
            int read;
            while ((read = await source.ReadAsync(buffer)) > 0) await copy.WriteAsync(buffer.AsMemory(0, read));
        }

        var names = string.Join(", ", levels);
        await SqlAsync(connection, $"""
            INSERT INTO ticks ("Id", "Token", "Exchange", "ExchangeTimestamp", "ReceivedAt", "LastPrice", "Volume", {names}) OVERRIDING SYSTEM VALUE
            SELECT id, token, (SELECT "Exchange" FROM ticks WHERE "Id" = -1), exchange_at, received_at, 0, 0, {names} FROM bench_stage ORDER BY id;
            DROP TABLE bench_stage;
            """);
    }

    static string Line(string name, List<double> ms, long rows, string frequency)
    {
        var s = ms.Order().ToList();
        double At(double q) => s[Math.Min(s.Count - 1, (int)(q * s.Count))];
        return string.Create(CultureInfo.InvariantCulture, $"| {name} | {s.Count} | {rows} | {At(0.5):0.00} | {At(0.95):0.00} | {At(0.99):0.00} | {s[^1]:0.00} | {s.Average():0.00} | {frequency} |");
    }

    static async Task<(List<double> Ms, IntegrityRead Last)> TimeAsync(int times, Func<Task<IntegrityRead>> read)
    {
        for (var i = 0; i < 3; i++) await read();                                  // warm up: compiled query, connection pool, cache
        var ms = new List<double>();
        IntegrityRead? last = null;
        for (var i = 0; i < times; i++)
        {
            var watch = Stopwatch.StartNew();
            last = await read();
            ms.Add(watch.Elapsed.TotalMilliseconds);
            Assert.Null(last.Problem);
        }

        return (ms, last!);
    }

    /// <summary>
    /// Loads every <c>depth_ticks_yyyy-MM-dd.csv</c> export in the folder (all days, so the table has realistic history), then times the gate's reads for the latest day through the real feed.
    /// </summary>
    [ScratchPgFact(needsRecordedTicks: true)]
    public async Task RecordedSession_QueryLatencyAndPlans()
    {
        var directory = Environment.GetEnvironmentVariable(ScratchPgFactAttribute.BenchVariable)!;
        var files = Directory.GetFiles(directory, "depth_ticks_*.csv").Order(StringComparer.Ordinal).ToList();
        Assert.NotEmpty(files);
        var date = DateOnly.ParseExact(Path.GetFileNameWithoutExtension(files[^1])["depth_ticks_".Length..], "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var (future, universe, expiry) = RecordedSession(directory, date);

        await using var temp = await CreateAsync();
        var connection = new NpgsqlConnectionStringBuilder(temp.ConnectionString) { Pooling = true, CommandTimeout = 120 }.ConnectionString;
        await using (var db = new NiftySignalDbContext(Options(connection)))
        {
            db.Ticks.Add(new Tick { Id = -1, Token = "template", Exchange = Exchange.Nfo, ExchangeTimestamp = DateTimeOffset.UnixEpoch, ReceivedAt = DateTimeOffset.UnixEpoch });
            await db.SaveChangesAsync();
        }

        var loading = Stopwatch.StartNew();
        foreach (var file in files) await LoadAsync(connection, file);
        DateTimeOffset At(string time) => new DateTimeOffset(date.ToDateTime(TimeOnly.Parse(time, CultureInfo.InvariantCulture)), Ist).ToUniversalTime();
        await using (var db = new NiftySignalDbContext(Options(connection)))
        {
            // about five years of older disconnections, then the day's four as the Host log shows them
            for (var i = 1; i <= 5_000; i++) db.DataGaps.Add(new DataGap { Id = i, StartedAt = At("09:15:00").AddDays(-1 - i / 4), EndedAt = At("09:15:02").AddDays(-1 - i / 4), Reason = "synthetic" });
            var id = 5_000;
            foreach (var (a, b) in new[] { ("12:45:46.096", "12:45:47.535"), ("13:20:36.949", "13:21:31.700"), ("13:57:47.961", "13:57:49.377"), ("14:21:52.305", "14:21:53.781") })
                db.DataGaps.Add(new DataGap { Id = ++id, StartedAt = At(a), EndedAt = At(b), Reason = "recorded" });
            await db.SaveChangesAsync();
        }

        await SqlAsync(connection, "DELETE FROM ticks WHERE \"Id\" = -1");
        await SqlAsync(connection, "VACUUM ANALYZE ticks");
        await SqlAsync(connection, "VACUUM ANALYZE data_gaps");

        var capture = new PlanCapture();
        var options = new ExecutionServiceOptions();
        var observer = await ObserverAsync(date, future, universe, expiry);
        var feed = new DbExecutionFeed(() => new AdaptiveObserverDbContext(observer), () => new NiftySignalDbContext(Options(connection, capture)), options);
        var session = (await feed.ReadSessionAsync(date, default)).Session!;
        var last = (DateTime)(await ScalarAsync(connection, $"SELECT max(\"ReceivedAt\") FROM ticks WHERE \"Token\" = '{future}'"))!;
        var end = new DateTimeOffset(DateTime.SpecifyKind(last, DateTimeKind.Utc));
        await feed.ReadTicksAsync(session, end, default);

        var report = new StringBuilder();
        var total = await ScalarAsync(connection, "SELECT count(*) FROM ticks");
        report.AppendLine("# Integrity query benchmark").AppendLine()
            .AppendLine($"PostgreSQL {await ScalarAsync(connection, "SHOW server_version")}, shared_buffers {await ScalarAsync(connection, "SHOW shared_buffers")}. Ticks loaded: {total} from {files.Count} day(s) in {loading.Elapsed.TotalSeconds:0} s; ticks table with indexes {await ScalarAsync(connection, "SELECT pg_size_pretty(pg_total_relation_size('ticks'))")}.")
            .AppendLine($"Session {date:yyyy-MM-dd}, {session.LotSizes.Count} option tokens and the future. Warm cache, one client, no concurrent ingestion.").AppendLine()
            .AppendLine("| Query | Runs | Rows | median ms | p95 ms | p99 ms | max ms | mean ms | Frequency |").AppendLine("|---|---|---|---|---|---|---|---|---|");

        capture.Wanted = "Recorded disconnections (every cycle)";
        await feed.ReadIntegrityAsync(session, null, default);
        var (gapMs, gaps) = await TimeAsync(2_000, () => feed.ReadIntegrityAsync(session, null, default));
        Assert.Equal(4, gaps.Disconnects.Count);
        var cycles = (int)(TimeSpan.FromHours(6.25) / options.PollInterval);
        report.AppendLine(Line("Recorded disconnections", gapMs, gaps.Disconnects.Count, $"once per cycle, at most {1 / options.PollInterval.TotalSeconds:0}/s"));

        var history = new List<(string Name, DateTimeOffset From, int Runs)>
        {
            ("History, last 60 s", end.AddSeconds(-60), 50), ("History, last 5 min", end.AddMinutes(-5), 30), ("History, last 30 min", end.AddMinutes(-30), 20),
            ("History, last 2 h", end.AddHours(-2), 10), ("History, whole session", At("09:15:00"), 10),
        };
        foreach (var (name, from, runs) in history)
        {
            capture.Wanted = null;
            var (ms, read) = await TimeAsync(runs, () => feed.ReadIntegrityAsync(session, from, default));
            var tokens = string.Join(",", session.LotSizes.Keys.Append(future).Select(t => $"'{t}'"));
            var expected = (long)(await ScalarAsync(connection, $"SELECT count(*) FROM ticks WHERE \"Token\" IN ({tokens}) AND \"ReceivedAt\" >= '{from:O}' AND \"ExchangeTimestamp\" < '{At("00:00:00").AddDays(1):O}' AND \"ExchangeTimestamp\" >= '{from.AddMinutes(-10):O}'"))!;
            Assert.Equal(expected, read.Receipts.Count);
            report.AppendLine(Line(name, ms, read.Receipts.Count, "once per start or rebuild; after a failure at most every 5 s"));
            // the plan is of the history statement, not the disconnection statement that precedes it
            capture.Wanted = null;
            await using var plan = new NpgsqlConnection(connection);
            await plan.OpenAsync();
            await using var explain = new NpgsqlCommand($"EXPLAIN (ANALYZE, BUFFERS) SELECT \"Token\", \"ReceivedAt\" FROM ticks WHERE \"Token\" = ANY(@tokens) AND \"ExchangeTimestamp\" >= @floor AND \"ExchangeTimestamp\" < @next AND \"ReceivedAt\" >= @from AND \"Id\" <= @upper", plan) { CommandTimeout = 0 };
            explain.Parameters.AddWithValue("tokens", session.LotSizes.Keys.Append(future).ToArray());
            explain.Parameters.AddWithValue("floor", from.AddMinutes(-10));
            explain.Parameters.AddWithValue("next", At("00:00:00").AddDays(1));
            explain.Parameters.AddWithValue("from", from);
            explain.Parameters.AddWithValue("upper", read.ThroughTickId);
            capture.Plans.AppendLine($"## {name} (equivalent statement)").AppendLine("```");
            await using (var reader = await explain.ExecuteReaderAsync())
                while (await reader.ReadAsync()) capture.Plans.AppendLine(reader.GetString(0));
            capture.Plans.AppendLine("```");
        }

        // for scale: the tick tail the service already read every cycle before this change (50 new rows each time)
        var tail = new List<double>();
        for (var i = 0; i < 300; i++)
        {
            await SqlAsync(connection, $"INSERT INTO ticks (\"Id\", \"Token\", \"Exchange\", \"ExchangeTimestamp\", \"ReceivedAt\", \"LastPrice\", \"Volume\") OVERRIDING SYSTEM VALUE SELECT m.id + g, '{future}', x.\"Exchange\", '{end:O}'::timestamptz, '{end:O}'::timestamptz, 0, 0 FROM (SELECT max(\"Id\") AS id FROM ticks) m, (SELECT \"Exchange\" FROM ticks LIMIT 1) x, generate_series(1, 50) g");
            var watch = Stopwatch.StartNew();
            await feed.ReadTicksAsync(session, end, default);
            tail.Add(watch.Elapsed.TotalMilliseconds);
            await feed.ReadIntegrityAsync(session, null, default);
        }

        report.AppendLine(Line("(existing) tick tail, 50 rows", tail, 50, "once per cycle, unchanged by Phase A"));
        report.AppendLine().AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"Additional steady load: at most {cycles} disconnection queries in a 6.25 h session, about {cycles * gapMs.Average() / 1000:0.0} s of client-measured query time ({gapMs.Average() * (1 / options.PollInterval.TotalSeconds) / 10:0.000} % of one connection). History reads add only what the table shows, per start."));
        report.AppendLine().AppendLine(capture.Plans.ToString());

        var folder = Environment.GetEnvironmentVariable("NSE_INTEGRITY_BENCH_OUT") is { Length: > 0 } o ? o : Path.GetTempPath();
        var target = Path.Combine(folder, "integrity-query-benchmark.md");
        await File.WriteAllTextAsync(target, report.ToString());
        output.WriteLine(report.ToString());
    }
}
