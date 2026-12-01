using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NiftySignal.Domain;
using NiftySignal.Domain.Entities;
using NiftySignal.Domain.Enums;
using NiftySignal.Host;
using NiftySignal.Ingestion.FlatTrade;
using NiftySignal.Ingestion.FlatTrade.Connectivity;
using NiftySignal.Notifications;
using NiftySignal.Persistence;
using NiftySignal.Tests.AdaptiveObserver;
using NiftySignal.Tests.Ingestion;

namespace NiftySignal.Tests.SessionShutdown;

/// <summary>The Host's last write of a session, through the real ingestion worker. All feed traffic is loopback.</summary>
public class HostFinalFlushTests
{
    static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(5);

    /// <summary>Fails a save before it commits, or after (the reply is lost).</summary>
    sealed class Faults : SaveChangesInterceptor
    {
        public int Saves;
        public Func<int, bool> FailBefore = _ => false;
        public Func<int, bool> FailAfter = _ => false;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default) =>
            FailBefore(++Saves) ? throw new TimeoutException("injected before commit") : new(result);

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default) =>
            FailAfter(Saves) ? throw new TimeoutException("injected after commit") : new(result);
    }

    sealed class Telegram : ITelegramNotifier
    {
        public List<string> Sent { get; } = [];
        public Task SendAsync(NotificationCategory category, string message, CancellationToken ct = default) { Sent.Add(message); return Task.CompletedTask; }
    }

    sealed class Case
    {
        public Faults Faults { get; } = new();
        public Telegram Telegram { get; } = new();
        readonly Action<DbContextOptionsBuilder<NiftySignalDbContext>> _provider;
        readonly ServiceProvider _services;

        public Case(string? postgres = null)
        {
            var memory = Guid.NewGuid().ToString();
            _provider = b => { if (postgres is null) b.UseInMemoryDatabase(memory); else b.UseNpgsql(postgres); };
            _services = new ServiceCollection().AddScoped(_ => Db(faulty: true)).BuildServiceProvider();
        }

        public NiftySignalDbContext Db(bool faulty = false)
        {
            var builder = new DbContextOptionsBuilder<NiftySignalDbContext>();
            _provider(builder);
            if (faulty) builder.AddInterceptors(Faults);
            return new NiftySignalDbContext(builder.Options);
        }

        public MarketDataIngestionWorker Worker(HostSessionProgress? progress) =>
            new(_services.GetRequiredService<IServiceScopeFactory>(), null!, Telegram, null!, null!, null!, null!,
                Options.Create(new MarketDataCollectionOptions()), NullLogger<MarketDataIngestionWorker>.Instance, null, progress);

        public async Task<List<Tick>> StoredAsync()
        {
            await using var db = Db();
            return await db.Ticks.AsNoTracking().OrderBy(t => t.Id).ToListAsync();
        }
    }

    static List<Tick> Ticks(int count)
    {
        var start = new DateTimeOffset(2026, 10, 7, 10, 0, 0, TimeSpan.Zero);
        return Enumerable.Range(1, count).Select(i => new Tick
        {
            // 100 ns steps below a microsecond, as the live receive time has
            Token = "T" + i % 7, Exchange = Exchange.Nfo, ExchangeTimestamp = start.AddSeconds(i / 100), ReceivedAt = start.AddTicks(i * 10_003L), LastPrice = i, Volume = i,
        }).ToList();
    }

    static void AllExactlyOnce(IEnumerable<Tick> stored, int count) =>
        Assert.Equal(Enumerable.Range(1, count).Select(i => (long)i), stored.Select(t => t.Volume));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AtTheClose_TheTickInHandAndTheQueuedTicksAreStoredOnce_WithOrWithoutAutomaticShutdown(bool automaticShutdown)
    {
        await using var proxy = new FakeProxy();
        var options = new FlatTradeOptions
        {
            UserId = "u", ApiKey = "app-key-value", ApiSecret = "app-secret-value", RestBaseUrl = "http://broker.invalid/api/", TokenExchangeUrl = "http://broker.invalid/trade/apitoken",
            WebSocketUrl = "ws://broker.invalid/feed",
            Proxy = new FlatTradeProxyOptions
            {
                Enabled = true, Host = "127.0.0.1", Port = proxy.Port, Username = FakeProxy.User, Password = FakeProxy.Password, ExpectedEgressIp = "2001:db8::513",
                EgressCheckUrl = "http://ipcheck.invalid/ip", EgressCheckTimeoutSeconds = 5, ConnectTimeoutSeconds = 5,
            },
        };
        var source = new FlatTradeTickSource(options, "u", "tok", [(Exchange.Nse, "26000")], new FakeGapRecorder(), NullLogger<FlatTradeTickSource>.Instance, new FlatTradeConnectivity(options.Proxy));
        var test = new Case();
        var worker = test.Worker(new HostSessionProgress(automaticShutdown));
        await worker.EngineSync.WaitAsync();                       // the loop takes the first tick and cannot get past it
        using var feed = new CancellationTokenSource();
        var loop = worker.RunTickLoopAsync(source, feed.Token, CancellationToken.None);
        proxy.PushTick.Release(5);
        for (var i = 0; i < 200 && proxy.PushTick.CurrentCount > 0; i++) await Task.Delay(50);
        await Task.Delay(1500);                                    // loopback delivery into the receive queue
        Assert.Empty(await test.StoredAsync());

        feed.Cancel();                                             // the market close
        Assert.True(await loop.WaitAsync(TimeSpan.FromSeconds(20)));

        var stored = await test.StoredAsync();
        Assert.Equal([100.5m, 101.5m, 101.5m, 101.5m, 101.5m, 101.5m], stored.Select(t => t.LastPrice));
        Assert.Equal(6, stored.Select(t => t.ReceivedAt).Distinct().Count());
    }

    [Fact]
    public async Task BufferedTicks_AreStoredInOrder_WhenAutomaticShutdownIsDisabled()
    {
        var test = new Case();
        var ticks = Ticks(2500);
        Assert.True(await test.Worker(new HostSessionProgress(false)).StoreSessionRemainderAsync(ticks, default, Fast));
        Assert.Empty(ticks);
        AllExactlyOnce(await test.StoredAsync(), 2500);
        Assert.Equal(3, test.Faults.Saves);
        Assert.Empty(test.Telegram.Sent);
    }

    [Fact]
    public async Task AFailedFinalWrite_IsRetried_AndNothingIsMissingOrDuplicated()
    {
        var test = new Case { Faults = { FailBefore = save => save is 2 or 3 } };
        Assert.True(await test.Worker(null).StoreSessionRemainderAsync(Ticks(2500), default, Fast));
        AllExactlyOnce(await test.StoredAsync(), 2500);
        Assert.Contains("could not be stored", Assert.Single(test.Telegram.Sent));
    }

    [Fact]
    public async Task AWriteThatCommittedButLostItsReply_IsNotWrittenAgain()
    {
        var test = new Case { Faults = { FailAfter = save => save == 2 } };
        var progress = new HostSessionProgress(true);
        Assert.True(await test.Worker(progress).StoreSessionRemainderAsync(Ticks(2500), default, Fast));
        AllExactlyOnce(await test.StoredAsync(), 2500);
        Assert.Equal(3, test.Faults.Saves);
        Assert.Equal(2500, progress.StoredTicks);
    }

    [PgMigrationFact]
    public async Task OnPostgreSql_ARejectedWriteAndALostReply_LeaveEveryTickExactlyOnce()
    {
        await using var temp = await TempAdaptiveDatabase.CreateAsync("niftysignal_ticks_test_");
        var test = new Case(temp.ConnectionString);
        await using (var db = test.Db()) await db.Database.EnsureCreatedAsync();
        await temp.ExecAsync("CREATE FUNCTION reject() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected'; END $$");
        await temp.ExecAsync("CREATE TRIGGER reject BEFORE INSERT ON ticks FOR EACH ROW WHEN (NEW.\"Volume\" = 1700) EXECUTE FUNCTION reject()");
        test.Faults.FailAfter = save => save == 1;                 // the first batch commits, its reply is lost
        var progress = new HostSessionProgress(true);
        var writing = test.Worker(progress).StoreSessionRemainderAsync(Ticks(2500), default, TimeSpan.FromMilliseconds(100));

        for (var i = 0; i < 200 && test.Faults.Saves < 4; i++) await Task.Delay(50);
        Assert.False(writing.IsCompleted);
        Assert.Equal(1000, (await test.StoredAsync()).Count);      // the rejected batch rolled back whole
        Assert.Contains("buffered ticks are not stored", progress.Blockers(ShutdownRig.Day).Single());

        await temp.ExecAsync("DROP TRIGGER reject ON ticks");
        Assert.True(await writing.WaitAsync(TimeSpan.FromSeconds(20)));
        AllExactlyOnce(await test.StoredAsync(), 2500);
    }

    [Fact]
    public async Task TheRealHost_StopsItself_OnlyAfterTheOutstandingWritesAreStored()
    {
        using var rig = new ShutdownRig();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Services.AddSingleton<TimeProvider>(rig.Time);
        builder.Services.AddSingleton<ITelegramNotifier>(new Telegram());
        builder.Services.AddHostSessionShutdown(new SessionShutdownOptions { Enabled = true, MarkerDirectory = rig.Directory, PollInterval = TimeSpan.FromSeconds(1) });
        using var host = builder.Build();
        var progress = host.Services.GetRequiredService<HostSessionProgress>();
        var down = true;
        var test = new Case { Faults = { FailBefore = _ => Volatile.Read(ref down) } };
        rig.At(9, 0);
        await host.StartAsync();
        var stopped = host.WaitForShutdownAsync();
        await Task.Delay(1500);                                    // the service sees the session running

        var writing = test.Worker(progress).StoreSessionRemainderAsync(Ticks(10), default, Fast);
        rig.At(15, 36);
        await Task.Delay(2500);
        Assert.False(stopped.IsCompleted);
        Assert.Null(SessionMarkers.Read(rig.Directory, SessionMarkers.Host, ShutdownRig.Day));

        Volatile.Write(ref down, false);
        Assert.True(await writing.WaitAsync(TimeSpan.FromSeconds(20)));
        progress.CollectionCompleted(ShutdownRig.Day);
        progress.FinalBarsWritten(ShutdownRig.Day);
        rig.At(15, 36, 10);
        await stopped.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.NotNull(SessionMarkers.Read(rig.Directory, SessionMarkers.Host, ShutdownRig.Day));
    }
}
