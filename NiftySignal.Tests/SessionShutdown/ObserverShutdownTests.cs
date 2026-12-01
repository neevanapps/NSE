using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Domain;
using NiftySignal.Host;
using NiftySignal.Tests.SessionShutdown;

namespace NiftySignal.Tests.AdaptiveObserver;

/// <summary>The Observer's end of session on the synthetic day of the checkpoint tests.</summary>
public sealed partial class AdaptiveCheckpointTests
{
    static async Task<AdaptiveObserverWorker.LiveState> StartAsync(ServiceProvider host, World world, Observer observer, DateTimeOffset? through = null)
    {
        await using var source = world.Source();
        await using var db = observer.Db();
        var started = await host.GetRequiredService<AdaptiveStateRecoveryService>().RecoverAsync(source, db, Context(), through ?? At0.AddSeconds(40), default);
        return new AdaptiveObserverWorker.LiveState(Context(), started);
    }

    static async Task<AdaptiveRuntimeStatus> StatusAsync(Observer observer)
    {
        await using var db = observer.Db();
        return (await db.Runtime.AsNoTracking().SingleAsync()).RuntimeStatus;
    }

    [PgMigrationFact]
    public async Task EndOfSession_ProcessesTheBacklog_SavesACheckpoint_AndClosesWithoutAnExtraBar()
    {
        var (world, _, reference, _) = await Reference();
        await using var observer = await Observer.CreateAsync();
        await using var host = Host(world, observer, checkpoints: true);
        var worker = host.GetRequiredService<AdaptiveObserverWorker>();
        var live = await StartAsync(host, world, observer);

        Assert.Empty(await worker.TryCompleteSessionAsync(live, default));

        Assert.Equal(AdaptiveRuntimeStatus.Closed, await StatusAsync(observer));
        await using var db = observer.Db();
        var complete = reference.Engine.FutureBars.Count(x => x.IsComplete);
        Assert.Equal(complete, await db.FutureBars.CountAsync());
        Assert.Equal(complete, (await db.Checkpoints.OrderByDescending(x => x.Id).FirstAsync()).LastBarSeq);
        Assert.Equal(0, await db.Weak2Observations.CountAsync(x => x.Status == AdaptiveObservationStatus.PendingH5));
        Assert.Equal(reference.LastProcessedTickId, (await db.Runtime.SingleAsync()).LastProcessedSourceTickId);
    }

    [PgMigrationFact]
    public async Task EndOfSession_StaysOpen_WhileTheFinalCheckpointCannotBeSaved()
    {
        var (world, _, _, _) = await Reference();
        await using var observer = await Observer.CreateAsync();
        await using var host = Host(world, observer, checkpoints: true);
        var worker = host.GetRequiredService<AdaptiveObserverWorker>();
        var live = await StartAsync(host, world, observer);
        observer.Saves.After = context =>
        {
            if (context.ChangeTracker.Entries<AdaptiveCheckpointRow>().Any()) throw new InvalidOperationException("injected");
        };

        Assert.Contains("checkpoint", Assert.Single(await worker.TryCompleteSessionAsync(live, default)));
        Assert.NotEqual(AdaptiveRuntimeStatus.Closed, await StatusAsync(observer));

        observer.Saves.After = null;
        Assert.Empty(await worker.TryCompleteSessionAsync(live, default));
        Assert.Equal(AdaptiveRuntimeStatus.Closed, await StatusAsync(observer));
    }

    [PgMigrationFact]
    public async Task EndOfSession_StaysOpen_WhileBarVerificationIsPending_AndRetriesItWithoutANewBar()
    {
        var (world, _, _, _) = await Reference();
        await using var observer = await Observer.CreateAsync();
        await using var host = Host(world, observer, checkpoints: true);
        var worker = host.GetRequiredService<AdaptiveObserverWorker>();
        var live = await StartAsync(host, world, observer);
        string table;
        await using (var db = observer.Db()) table = db.Model.FindEntityType(typeof(AdaptiveBarCloseAtmRow))!.GetTableName()!;
        async Task Sql(string sql)
        {
            await using var db = observer.Db();
            await db.Database.ExecuteSqlRawAsync(sql);
        }

        await Sql($"ALTER TABLE \"{table}\" RENAME TO hidden_close_atm");
        var blockers = await worker.TryCompleteSessionAsync(live, default);
        Assert.Contains(blockers, b => b.Contains("queued for retry"));
        Assert.NotEqual(AdaptiveRuntimeStatus.Closed, await StatusAsync(observer));

        await Sql($"ALTER TABLE hidden_close_atm RENAME TO \"{table}\"");
        Assert.Empty(await worker.TryCompleteSessionAsync(live, default));
        await using var check = observer.Db();
        Assert.Equal(await check.FutureBars.CountAsync(), await check.BarCloseAtm.CountAsync());
    }

    [PgMigrationFact]
    public async Task EndOfSession_StaysOpen_WhenTheBacklogCannotBeProcessed()
    {
        var (world, _, _, _) = await Reference();
        await using var observer = await Observer.CreateAsync();
        await using var host = Host(world, observer, checkpoints: true);
        var worker = host.GetRequiredService<AdaptiveObserverWorker>();
        var live = await StartAsync(host, world, observer);
        observer.Saves.After = context =>
        {
            if (context.ChangeTracker.Entries<AdaptiveFutureBarRow>().Any()) throw new InvalidOperationException("injected");
        };

        await Assert.ThrowsAnyAsync<Exception>(() => worker.TryCompleteSessionAsync(live, default));
        Assert.NotEqual(AdaptiveRuntimeStatus.Closed, await StatusAsync(observer));
    }

    [PgMigrationFact]
    public async Task EndOfSession_NeverCompletesAfterARetryQueueOverflow_UntilARestartHasReplayedTheDroppedBars()
    {
        var (world, _, _, _) = await Reference();
        await using var observer = await Observer.CreateAsync();
        await using var host = Host(world, observer, checkpoints: true);
        var worker = host.GetRequiredService<AdaptiveObserverWorker>();
        var live = await StartAsync(host, world, observer);
        var supplemental = host.GetRequiredService<AdaptiveSupplementalPersistence>();
        supplemental.CloseAtmRetryCapacity = 1;
        string table;
        await using (var db = observer.Db()) table = db.Model.FindEntityType(typeof(AdaptiveBarCloseAtmRow))!.GetTableName()!;
        async Task Sql(string sql)
        {
            await using var db = observer.Db();
            await db.Database.ExecuteSqlRawAsync(sql);
        }
        async Task<int> CheckpointsAsync()
        {
            await using var db = observer.Db();
            return await db.Checkpoints.CountAsync();
        }

        var before = await CheckpointsAsync();
        await Sql($"ALTER TABLE \"{table}\" RENAME TO hidden_close_atm");
        Assert.NotEmpty(await worker.TryCompleteSessionAsync(live, default));
        Assert.True(supplemental.DroppedRetryCount(live.Context.Session.Id) > 0);

        // the database recovers: the queue drains, the dropped bars are still unverified
        await Sql($"ALTER TABLE hidden_close_atm RENAME TO \"{table}\"");
        var blockers = await worker.TryCompleteSessionAsync(live, default);
        Assert.Equal(0, supplemental.PendingCloseAtmRetryCount);
        Assert.Contains("dropped from a full retry queue", Assert.Single(blockers));
        Assert.NotEqual(AdaptiveRuntimeStatus.Closed, await StatusAsync(observer));
        Assert.Equal(before, await CheckpointsAsync());

        await using var restarted = Host(world, observer, checkpoints: true);
        var second = restarted.GetRequiredService<AdaptiveObserverWorker>();
        // as after a real restart: the recovery reads up to the present
        Assert.Empty(await second.TryCompleteSessionAsync(await StartAsync(restarted, world, observer, DateTimeOffset.UtcNow), default));
        await using var check = observer.Db();
        Assert.Equal(await check.FutureBars.CountAsync(), await check.BarCloseAtm.CountAsync());
        Assert.Equal(AdaptiveRuntimeStatus.Closed, await StatusAsync(observer));
    }

    [PgMigrationFact]
    public async Task WithAutomaticShutdownOn_ALateStartedObserverAlsoWaitsForTheHostBeforeClosing()
    {
        await using var observer = await Observer.CreateAsync();
        var (world, _, _, _) = await Reference();
        await using var host = Host(world, observer, checkpoints: true);
        using var rig = new ShutdownRig();
        var weekday = true;
        var close = new TimeOnly(15, 35);
        AdaptiveObserverWorker Worker(bool enabled) =>
            ActivatorUtilities.CreateInstance<AdaptiveObserverWorker>(host, rig.Gate(SessionMarkers.Observer, close, enabled));
        var enabled = Worker(true);                                // never seen running before 15:30: it will not stop itself

        Assert.True(enabled.HostConfirmationOutstanding(Day, weekday, close));
        Assert.False(enabled.HostConfirmationOutstanding(Day, weekday, new TimeOnly(15, 34, 59)));
        Assert.False(enabled.HostConfirmationOutstanding(Day, weekday: false, close));
        Assert.False(Worker(false).HostConfirmationOutstanding(Day, weekday, close));
        SessionMarkers.Write(rig.Directory, new SessionMarker(SessionMarkers.Host, Day, ShutdownRig.Ist(Day, 15, 36), "test", "test"));
        Assert.False(enabled.HostConfirmationOutstanding(Day, weekday, close));
    }

    [PgMigrationFact]
    public async Task EndOfSession_WaitsForTheHostMarker_ThenCompletesOnce()
    {
        var (world, _, _, _) = await Reference();
        await using var observer = await Observer.CreateAsync();
        await using var host = Host(world, observer, checkpoints: true);
        using var rig = new ShutdownRig();
        var gate = rig.Gate(SessionMarkers.Observer, new TimeOnly(15, 35));
        rig.Time.Now = ShutdownRig.Ist(Day, 10, 0);
        Assert.True(gate.Observe());
        var worker = ActivatorUtilities.CreateInstance<AdaptiveObserverWorker>(host, gate);
        worker.MarkHistoricalBootstrapDone(Day);
        async Task StepAt(int minute, int second)
        {
            rig.Time.Now = ShutdownRig.Ist(Day, 15, minute, second);
            await worker.EndSessionForShutdownAsync(Day, rig.Time.Now, default);
        }

        await StepAt(35, 0);
        await StepAt(36, 0);
        Assert.Equal(0, rig.Stops);
        Assert.Equal(AdaptiveRuntimeStatus.Live, await StatusAsync(observer));

        SessionMarkers.Write(rig.Directory, new SessionMarker(SessionMarkers.Host, Day, rig.Time.Now, "test", "test"));
        await StepAt(36, 10);
        await StepAt(36, 20);
        Assert.Equal(1, rig.Stops);
        Assert.Equal(AdaptiveRuntimeStatus.Closed, await StatusAsync(observer));
        Assert.NotNull(SessionMarkers.Read(rig.Directory, SessionMarkers.Observer, Day));
    }
}
