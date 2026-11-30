using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NiftySignal.AdaptiveObserver;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Host;
using Xunit.Abstractions;

namespace NiftySignal.Tests.AdaptiveObserver;

/// <summary>The worker's own heartbeat and failure behaviour around the observation reads, on a real PostgreSQL server. Synthetic data, disposable databases.</summary>
[Collection("adaptive-postgres")]
public sealed class AdaptiveObserverPausePostgresTests(ITestOutputHelper output) : IDisposable
{
    const int Seconds = 600, Rate = 8;
    static readonly DateTimeOffset At0 = PauseWorld.At0;
    static readonly DateTimeOffset End = At0.AddSeconds(Seconds + 5);

    readonly ActivityListener _listener = Listen();

    static ActivityListener Listen()
    {
        // The source must exist first: while it is being constructed the static property is still null in ShouldListenTo.
        _ = AdaptiveLiveTelemetry.Source.Name;
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source == AdaptiveLiveTelemetry.Source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    public void Dispose() => _listener.Dispose();

    static bool In(string name)
    {
        for (var activity = Activity.Current; activity is not null; activity = activity.Parent)
            if (activity.OperationName == name) return true;
        return false;
    }

    sealed class Log : ILoggerProvider, ILogger
    {
        public readonly List<string> Warnings = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
        void ILogger.Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
        {
            if (level >= LogLevel.Warning) lock (Warnings) Warnings.Add(format(state, ex));
        }
        public void Dispose() { }
    }

    sealed record Poll(double Milliseconds, double SilenceMs, int Batches, List<Probe.Beat> Beats, DateTimeOffset? ProcessedAfter, int Second);

    /// <summary>Polls from the given second to the end of the session; <paramref name="batches"/> counts the observation reads made inside bar processing.</summary>
    static async Task<List<Poll>> Run(PauseWorld world, AdaptiveObserverWorker worker, AdaptiveObserverWorker.LiveState live, int fromSecond, Func<int> batches)
    {
        var polls = new List<Poll>();
        for (var second = fromSecond; second <= Seconds + 5; second++)
        {
            var now = At0.AddSeconds(second);
            await world.FeedThroughAsync(now);
            var before = batches();
            var from = Stopwatch.GetTimestamp();
            await worker.PollLiveAsync(live, now, default);
            var to = Stopwatch.GetTimestamp();
            polls.Add(new Poll(Stopwatch.GetElapsedTime(from, to).TotalMilliseconds, world.Probe.Heartbeats.LongestSilenceMs(from, to), batches() - before,
                world.Probe.Heartbeats.Written.Where(b => b.Stamp >= from && b.Stamp <= to).ToList(), live.LastProcessedAvailableAt, second));
        }

        return polls;
    }

    static async Task<SortedDictionary<string, string>> CleanRun()
    {
        await using var world = await PauseWorld.CreateAsync(Seconds, Rate);
        await using var host = world.Host();
        var live = await world.StartAsync(host, At0.AddSeconds(20));
        await Run(world, host.GetRequiredService<AdaptiveObserverWorker>(), live, 21, () => 0);
        await using var db = world.Observer();
        Assert.True(await db.Weak2Observations.CountAsync(x => x.Status == AdaptiveObservationStatus.Completed) >= 2, "the synthetic session needs completed observations");
        return await world.FingerprintAsync();
    }

    sealed record Gap(double FinalizeMs, int Batches, double LongestBatchMs, double LongestWithoutProgressMs, double LongestAdvanceMs, int Advances, long Queries, int PeakTicks, double HeapMb, List<string> Rows);

    /// <summary>
    /// One observation finalised, then nothing for <paramref name="gapMinutes"/>, then another: the shape of 11:01 on 30 November. Without <paramref name="advance"/> the service reads as release b2cfa74 does (the
    /// advance method is the only new read path); with it the cache is advanced every five simulated seconds, as the worker does every second.
    /// </summary>
    static async Task<Gap> RunGap(int gapMinutes, int rate, bool advance)
    {
        const int BarSeconds = 60;
        var late = 5 + gapMinutes;
        var seconds = (late + 8) * BarSeconds;
        await using var world = await PauseWorld.CreateAsync(seconds, rate);
        var context = PauseWorld.Context();
        var service = new AdaptiveWeak2ObservationService(Microsoft.Extensions.Logging.Abstractions.NullLogger<AdaptiveWeak2ObservationService>.Instance);
        var advances = new List<double>();
        Gap? result = null;
        for (var seq = 1; seq <= late + 7; seq++)
        {
            var end = At0.AddSeconds(seq * BarSeconds);
            if (advance && seq > 1)
                for (var at = end.AddSeconds(-BarSeconds + 5); at <= end; at = at.AddSeconds(5))
                {
                    await world.FeedThroughAsync(at);
                    await using var s = world.Source();
                    await using var o = world.Observer();
                    var from = Stopwatch.GetTimestamp();
                    await service.AdvanceAsync(s, o, context, default);
                    advances.Add(Stopwatch.GetElapsedTime(from).TotalMilliseconds);
                }

            await world.FeedThroughAsync(end.AddSeconds(2));
            await using var source = world.Source();
            await using var db = world.Observer();
            db.FutureBars.Add(new AdaptiveFutureBarRow { SessionId = 1, BarSeq = seq, StartAvailableAtUtc = end.AddSeconds(-BarSeconds), EndAvailableAtUtc = end, Close = 23000 + seq });
            foreach (var trigger in new[] { 3, late })
                if (seq == trigger)
                    db.Weak2Observations.Add(new AdaptiveWeak2ObservationRow
                    {
                        SessionId = 1, StrongBaseBarSeq = trigger - 2, Weak1BarSeq = trigger - 1, TriggerBarSeq = trigger, H5TargetBarSeq = trigger + 5, OptionSide = NiftySignal.Domain.Enums.OptionType.Put,
                        TriggerTimestampUtc = end, ReversalDirection = -1, OldTrendDirection = 1, Status = AdaptiveObservationStatus.PendingH5, SelectionPolicy = AdaptiveWeak2ObservationService.SelectionPolicyV1,
                    });
            await db.SaveChangesAsync();

            var flow = AdaptiveCoreParityTests.MakeFlowState(seq, .1, 1, 1, null);
            var package = new AdaptiveCompletedBarPackage(flow.Bar, flow, new OptionBandBarResult(null, false, null, null, null, null, "unavailable"), [], false);
            var batches = service.SourceBatchesRead;
            var queries = world.Probe.SourceReads.Milliseconds.Count;
            var mark = Stopwatch.GetTimestamp(); var longestSilent = 0d;
            var started = mark;
            await service.ProcessPackageAsync(source, db, context, package, default, _ =>
            {
                longestSilent = Math.Max(longestSilent, Stopwatch.GetElapsedTime(mark).TotalMilliseconds); mark = Stopwatch.GetTimestamp();
                return Task.CompletedTask;
            });
            if (seq != late + 5) continue;
            var took = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var durations = world.Probe.SourceReads.Milliseconds.Skip(queries).ToList();
            var rows = (await db.Weak2Observations.AsNoTracking().OrderBy(x => x.TriggerBarSeq).ToListAsync())
                .Select(row => string.Join('|', typeof(AdaptiveWeak2ObservationRow).GetProperties().Where(p => p.Name != "Id").Select(p => $"{p.Name}={p.GetValue(row)}"))).ToList();
            result = new Gap(took, service.SourceBatchesRead - batches, durations.DefaultIfEmpty().Max(), longestSilent, advances.DefaultIfEmpty().Max(), advances.Count,
                world.Probe.SourceReads.Milliseconds.Count, service.PeakCachedTicks, GC.GetTotalMemory(true) / 1048576.0, rows);
        }

        return result!;
    }

    [PgMigrationFact]
    public async Task AFinalizationAfterALongGap_OnPostgreSql_IsShortWithTheAdvancedCache_AndGivesTheSameRows()
    {
        var minutes = int.TryParse(Environment.GetEnvironmentVariable("NSE_PAUSE_GAP_MINUTES"), out var m) ? m : 10;
        var rate = int.TryParse(Environment.GetEnvironmentVariable("NSE_PAUSE_GAP_RATE"), out var r) ? r : 8;
        var before = await RunGap(minutes, rate, advance: false);
        var after = await RunGap(minutes, rate, advance: true);
        foreach (var (name, g) in new[] { ("without advance", before), ("with advance", after) })
            output.WriteLine(FormattableString.Invariant($"gap {minutes} min, rate {rate}, {name}: finalization {g.FinalizeMs:0} ms, {g.Batches} batches, longest source query {g.LongestBatchMs:0} ms, longest without progress {g.LongestWithoutProgressMs:0} ms, longest advance {g.LongestAdvanceMs:0} ms over {g.Advances} calls, source queries {g.Queries}, peak cache {g.PeakTicks} ticks, managed heap {g.HeapMb:0} MB"));
        if (Environment.GetEnvironmentVariable("NSE_PAUSE_OUT") is { Length: > 0 } path)
            await File.WriteAllTextAsync(path, string.Join('\n', new[] { before, after }.Select(g => g with { Rows = [] }).Select(g => g.ToString())));

        Assert.Equal(2, before.Rows.Count);
        Assert.All(before.Rows, row => Assert.Contains("Status=Completed", row));
        Assert.Equal(before.Rows, after.Rows);
        Assert.True(after.Batches <= 2, $"{after.Batches} batches with the advanced cache");
        Assert.True(before.Batches > after.Batches);
    }

    [PgMigrationFact]
    public async Task FailingCacheReads_AndSlowFinalizationReads_KeepTheHeartbeatMoving_WithoutAdvancingAheadOfProcessing_AndWithIdenticalResults()
    {
        var expected = await CleanRun();
        await using var world = await PauseWorld.CreateAsync(Seconds, Rate);
        var log = new Log();
        await using var host = world.Host(log);
        var live = await world.StartAsync(host, At0.AddSeconds(20));
        var slow = 0; var failed = 0;
        world.Probe.SourceReads.Before = async (command, ct) =>
        {
            if (!Probe.Reads.IsObservationBatch(command)) return;
            if (In("poll.observations-cache")) { failed++; throw new TimeoutException("injected cache read failure"); }
            if (In("bar.observations")) { slow++; await Task.Delay(700, ct); }
        };

        var polls = await Run(world, host.GetRequiredService<AdaptiveObserverWorker>(), live, 21, () => slow);

        var longReads = polls.Where(p => p.Batches >= 3).ToList();
        foreach (var p in longReads) output.WriteLine($"second {p.Second}: {p.Batches} slow batches, poll {p.Milliseconds:0} ms, longest heartbeat silence {p.SilenceMs:0} ms, {p.Beats.Count} beats");
        Assert.True(failed > 0, "no cache read was failed");
        Assert.NotEmpty(longReads);
        foreach (var p in longReads)
        {
            Assert.True(p.SilenceMs < 2500, $"{p.SilenceMs:0} ms without a heartbeat during a {p.Milliseconds:0} ms poll");
            // A heartbeat during the work reports only what the engine has processed, keeps the status and never runs ahead.
            Assert.All(p.Beats, b => { Assert.True(b.Processed <= p.ProcessedAfter); Assert.Equal(p.Beats[0].Status, b.Status); Assert.True(b.Processed <= At0.AddSeconds(p.Second - 2)); });
            Assert.Equal(p.Beats.OrderBy(b => b.Processed).Select(b => b.Processed), p.Beats.Select(b => b.Processed));
        }

        Assert.Contains(log.Warnings, w => w.Contains("tick cache could not be advanced"));
        // Rate limited: at most one warning per simulated minute.
        Assert.InRange(log.Warnings.Count(w => w.Contains("tick cache could not be advanced")), 1, Seconds / 60 + 1);
        world.Probe.SourceReads.Before = null;
        Assert.Equal(expected, await world.FingerprintAsync());

        // Late restart with the same slow reads: verification re-reads the session and keeps reporting; status stays Rebuilding until it is done.
        var verifyBatches = 0;
        world.Probe.SourceReads.Before = async (command, ct) => { if (Probe.Reads.IsObservationBatch(command) && In("recovery.verify")) { verifyBatches++; await Task.Delay(700, ct); } };
        await using var restarted = world.Host();
        var from = Stopwatch.GetTimestamp();
        await world.StartAsync(restarted, End);
        var to = Stopwatch.GetTimestamp();
        var silence = world.Probe.Heartbeats.LongestSilenceMs(from, to);
        output.WriteLine($"restart: {verifyBatches} slow verification batches, {Stopwatch.GetElapsedTime(from, to).TotalMilliseconds:0} ms, longest heartbeat silence {silence:0} ms");
        Assert.True(verifyBatches >= 5, $"{verifyBatches} verification batches");
        Assert.True(silence < 2500, $"{silence:0} ms");
        var beats = world.Probe.Heartbeats.Written.Where(b => b.Stamp >= from && b.Stamp <= to).ToList();
        Assert.All(beats.SkipLast(1), b => Assert.NotEqual(AdaptiveRuntimeStatus.Live, b.Status));
        Assert.Equal(AdaptiveRuntimeStatus.Live, beats[^1].Status);
        Assert.Equal(expected, await world.FingerprintAsync());

        // Verification still rejects a deliberately changed historical row, and does not overwrite it.
        world.Probe.SourceReads.Before = null;
        long id;
        await using (var db = world.Observer())
        {
            var row = await db.Weak2Observations.Where(x => x.Status == AdaptiveObservationStatus.Completed).OrderBy(x => x.TriggerBarSeq).FirstAsync();
            row.PnlPoints += 1; id = row.Id;
            await db.SaveChangesAsync();
        }

        await using var rejected = world.Host(checkpoints: false);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => world.StartAsync(rejected, End));
        Assert.Contains("PnlPoints", error.Message);
        await using var after = world.Observer();
        Assert.NotEqual(AdaptiveRuntimeStatus.Live, (await after.Runtime.SingleAsync()).RuntimeStatus);
        Assert.True((await after.Weak2Observations.SingleAsync(x => x.Id == id)).PnlPoints is not null);
    }

    [PgMigrationFact]
    public async Task ASlowCacheRead_IsCancelledAtItsTimeLimit_AndAFailedFinalizationReadIsRecoveredFrom()
    {
        var expected = await CleanRun();
        await using var world = await PauseWorld.CreateAsync(Seconds, Rate);
        var log = new Log();
        await using var host = world.Host(log);
        var worker = host.GetRequiredService<AdaptiveObserverWorker>();
        var live = await world.StartAsync(host, At0.AddSeconds(20));

        // A cache read that would hang is given up after the time limit; the poll completes.
        world.Probe.SourceReads.Before = async (command, ct) => { if (Probe.Reads.IsObservationBatch(command) && In("poll.observations-cache")) await Task.Delay(TimeSpan.FromSeconds(60), ct); };
        await world.FeedThroughAsync(At0.AddSeconds(120));
        var from = Stopwatch.GetTimestamp();
        await worker.PollLiveAsync(live, At0.AddSeconds(120), default);
        var took = Stopwatch.GetElapsedTime(from).TotalMilliseconds;
        output.WriteLine($"poll with a hanging cache read: {took:0} ms");
        Assert.InRange(took, 1900, 30000);
        Assert.Contains(log.Warnings, w => w.Contains("tick cache could not be advanced"));
        from = Stopwatch.GetTimestamp();
        await worker.PollLiveAsync(live, At0.AddSeconds(120.5), default);                 // throttled: not tried again at once
        Assert.True(Stopwatch.GetElapsedTime(from).TotalMilliseconds < 1500);

        // A failure of a finalization read fails the poll as before (the service then marks itself Degraded and recovers).
        world.Probe.SourceReads.Before = (command, _) => Probe.Reads.IsObservationBatch(command) && (In("bar.observations") || In("poll.observations-cache"))
            ? throw new TimeoutException("injected finalization read failure") : Task.CompletedTask;
        var thrown = false;
        var second = 121;
        for (; second <= Seconds + 5 && !thrown; second++)
        {
            await world.FeedThroughAsync(At0.AddSeconds(second));
            try { await worker.PollLiveAsync(live, At0.AddSeconds(second), default); }
            // EF wraps the failure, as it does a real database error.
            catch (Exception ex) when (ex.GetBaseException() is TimeoutException) { thrown = true; }
        }

        Assert.True(thrown, "no finalization read happened");
        world.Probe.SourceReads.Before = null;
        await using var recovered = world.Host();
        var resumed = await world.StartAsync(recovered, At0.AddSeconds(second));
        await Run(world, recovered.GetRequiredService<AdaptiveObserverWorker>(), resumed, second + 1, () => 0);
        var actual = await world.FingerprintAsync();
        foreach (var (table, print) in expected.Where(x => actual[x.Key] != x.Value)) output.WriteLine($"differs {table}: clean {print} / recovered {actual[table]}");
        output.WriteLine($"failed at second {second - 1}");
        Assert.Equal(expected, actual);
    }
}
