using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Components.Dashboard;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain.Configuration;
using NiftySignal.Domain.Enums;
using NiftySignal.Ingestion.FlatTrade;
using NiftySignal.Persistence;

namespace NiftySignal.Tests.Dashboard;

/// <summary>Historical replay mode of the Dashboard: off unless explicitly enabled, isolated when on, and normal live behaviour unchanged.</summary>
public class ReplayModeTests
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static DateOnly IstDay(DateTimeOffset t) => DateOnly.FromDateTime(t.ToOffset(Ist).DateTime);

    sealed class ObserverFactory : IDbContextFactory<AdaptiveObserverDbContext>
    {
        readonly DbContextOptions<AdaptiveObserverDbContext> _o = new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        public AdaptiveObserverDbContext CreateDbContext() => new(_o);
        public Task<AdaptiveObserverDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
    }

    sealed class SourceFactory : IDbContextFactory<NiftySignalDbContext>
    {
        readonly DbContextOptions<NiftySignalDbContext> _o = new DbContextOptionsBuilder<NiftySignalDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        public NiftySignalDbContext CreateDbContext() => new(_o);
        public Task<NiftySignalDbContext> CreateDbContextAsync(CancellationToken ct = default) => Task.FromResult(CreateDbContext());
    }

    sealed class Pricing : IOptionsMonitor<PricingOptions>
    {
        public PricingOptions CurrentValue { get; } = new();
        public PricingOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PricingOptions, string?> listener) => null;
    }

    sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new InvalidOperationException("no broker in tests");
        }
    }

    static Dictionary<string, string?> Isolated() => new()
    {
        ["Replay:Enabled"] = "true",
        ["ConnectionStrings:NiftySignalDb"] = "Host=127.0.0.1;Port=54340;Database=replay_trading;Username=u",
        ["ConnectionStrings:TradingPaperLive"] = "Host=127.0.0.1;Port=54340;Database=replay_ledger;Username=u",
        ["ObserverHealth:Telegram"] = "false",
        ["ExecutionHealth:Telegram"] = "false",
        ["AdaptiveScreenshots:Enabled"] = "false",
        ["Telegram:BotToken"] = "",
    };

    static IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    /// <summary>A replay clock that reads the given instant as "now".</summary>
    static ReplayDashboardClock At(DateTimeOffset simulated)
    {
        var real = DateTimeOffset.UtcNow;
        var clock = new ReplayDashboardClock(() => real);
        clock.Apply(real - simulated);
        return clock;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void NotEnabled_RegistersNothing_AndEverythingReadsTheSystemClock(string? enabled)
    {
        var services = new ServiceCollection();
        // even a configuration pointing at real databases is accepted: replay mode simply is not there
        var config = Config(new() { ["Replay:Enabled"] = enabled, ["ConnectionStrings:NiftySignalDb"] = "Host=db;Port=5432;Database=niftysignal" });
        Assert.False(ReplayMode.Register(services, config));
        Assert.Empty(services);
        using var provider = services.BuildServiceProvider();
        var clock = DashboardClock.From(provider);
        Assert.Same(DashboardClock.Live, clock);
        Assert.False(clock.IsReplay);
        var before = DateTimeOffset.UtcNow;
        Assert.InRange(clock.UtcNow, before, DateTimeOffset.UtcNow);
        Assert.Equal(IstDay(DateTimeOffset.UtcNow), clock.TodayIst);
    }

    [Fact]
    public void Enabled_OnIsolatedScratchDatabases_RegistersTheReplayClock()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        Assert.True(ReplayMode.Register(services, Config(Isolated())));
        using var provider = services.BuildServiceProvider();
        var clock = Assert.IsType<ReplayDashboardClock>(DashboardClock.From(provider));
        Assert.Same(clock, provider.GetRequiredService<ReplayDashboardClock>());
        Assert.Single(provider.GetServices<IHostedService>().OfType<ReplayClockReader>());
        Assert.Null(provider.GetService<TimeProvider>());                    // framework clocks (cookies, antiforgery) are left alone
    }

    [Theory]
    [InlineData("ConnectionStrings:NiftySignalDb", "Host=10.0.0.5;Port=54340;Database=replay_trading")]
    [InlineData("ConnectionStrings:NiftySignalDb", "Host=127.0.0.1;Port=5432;Database=replay_trading")]
    [InlineData("ConnectionStrings:NiftySignalDb", "Host=127.0.0.1;Database=replay_trading")]
    [InlineData("ConnectionStrings:NiftySignalDb", "Host=127.0.0.1;Port=54340;Database=niftysignal")]
    [InlineData("ConnectionStrings:NiftySignalDb", "")]
    [InlineData("ConnectionStrings:TradingPaperLive", "Host=127.0.0.1;Port=54340;Database=niftysignal_trading_paper")]
    [InlineData("ConnectionStrings:TradingPaperLive", "Host=127.0.0.1;Port=54341;Database=replay_ledger")]
    [InlineData("Telegram:BotToken", "123:abc")]
    [InlineData("ObserverHealth:Telegram", "true")]
    [InlineData("ExecutionHealth:Telegram", null)]
    [InlineData("AdaptiveScreenshots:Enabled", "true")]
    public void Enabled_OnAnythingElse_RefusesToStart_AndRegistersNothing(string key, string? value)
    {
        var values = Isolated();
        values[key] = value;
        var services = new ServiceCollection();
        var error = Assert.Throws<InvalidOperationException>(() => ReplayMode.Register(services, Config(values)));
        Assert.StartsWith("Replay mode refused to start", error.Message);
        Assert.Empty(services);
    }

    [Fact]
    public void ReplayClock_RunsAtRealSpeedFromThePublishedShift_AndReportsOnlyARewind()
    {
        var real = new DateTimeOffset(2026, 11, 28, 6, 0, 0, TimeSpan.Zero);
        var clock = new ReplayDashboardClock(() => real);
        Assert.False(clock.Published);
        Assert.Equal(real, clock.UtcNow);
        var rewinds = 0;
        clock.Rewound += () => rewinds++;

        var shift = TimeSpan.FromDays(5);
        clock.Apply(shift);
        Assert.True(clock.Published);
        Assert.Equal(real - shift, clock.UtcNow);
        Assert.Equal(new DateOnly(2026, 11, 23), clock.TodayIst);
        real = real.AddSeconds(30);
        Assert.Equal(real - shift, clock.AsTimeProvider.GetUtcNow());

        clock.Apply(shift);                                                  // the same value again
        clock.Apply(shift - TimeSpan.FromMinutes(10));                       // restarted later in the day
        Assert.Equal(0, rewinds);
        clock.Apply(shift + TimeSpan.FromHours(1));                          // restarted earlier
        Assert.Equal(1, rewinds);
    }

    static AdaptiveSessionStateRow Session(long id, DateOnly day) => new()
    {
        Id = id, TradeDate = day, ModelVersion = "adaptive-fixed13650-v1", SourceBranch = "t", SourceCommitSha = "t", BuildUtc = DateTimeOffset.UtcNow, FutureToken = "F", FutureSymbol = "F", FutureExpiry = day.AddDays(20),
        OpeningWindowStartUtc = DateTimeOffset.UtcNow, OpeningWindowEndUtc = DateTimeOffset.UtcNow, EstimatorName = "x", CreatedAtUtc = DateTimeOffset.UtcNow, BaseBarVolume = 13_650,
    };

    static async Task<ObserverFactory> SeedSessionsAsync(params DateOnly[] days)
    {
        var factory = new ObserverFactory();
        await using var db = factory.CreateDbContext();
        for (var i = 0; i < days.Length; i++)
        {
            db.Sessions.Add(Session(i + 1, days[i]));
            db.Runtime.Add(new AdaptiveObserverRuntimeRow { SessionId = i + 1, RuntimeStatus = AdaptiveRuntimeStatus.Live, LastHeartbeatUtc = DateTimeOffset.UtcNow });
        }

        await db.SaveChangesAsync();
        return factory;
    }

    [Fact]
    public async Task ObserverReads_FollowTheSystemDayNormally_AndTheSimulatedDayInReplay_NeverALaterOne()
    {
        var today = IstDay(DateTimeOffset.UtcNow);
        var replayDay = today.AddDays(-5);
        var factory = await SeedSessionsAsync(replayDay.AddDays(-1), replayDay, replayDay.AddDays(1), today);
        var live = new AdaptiveObserverDataService(factory, NullLogger<AdaptiveObserverDataService>.Instance);
        Assert.Equal(today, (await live.LoadSnapshotAsync(10))!.Session.TradeDate);

        var clock = At(DateTimeOffset.UtcNow.AddDays(-5));
        var replay = new AdaptiveObserverDataService(factory, NullLogger<AdaptiveObserverDataService>.Instance, clock);
        Assert.Equal(replayDay, (await replay.LoadSnapshotAsync(10))!.Session.TradeDate);
        Assert.Equal(replayDay, (await replay.LoadHeaderAsync())!.Session.TradeDate);
        var earlier = await replay.LoadSessionsBeforeAsync(clock.TodayIst);
        Assert.Equal([replayDay.AddDays(-1)], earlier.Select(x => x.TradeDate));          // neither the replayed day, nor a later one, nor today
    }

    static LiveDataService Live(CountingHandler broker, DashboardClock? clock) => new(new SourceFactory(),
        new FlatTradeAuthClient(new HttpClient(broker), Options.Create(new FlatTradeOptions { UserId = "t", ApiKey = "t", ApiSecret = "t" })), new Pricing(),
        NullLogger<LiveDataService>.Instance, startPolling: false, clock);

    [Fact]
    public async Task LiveQuotes_InReplay_NeverAskTheBroker_AndStartAgainAfterARewind()
    {
        var broker = new CountingHandler();
        var real = DateTimeOffset.UtcNow;
        var clock = new ReplayDashboardClock(() => real);
        clock.Apply(TimeSpan.FromDays(5));
        using var live = Live(broker, clock);
        Assert.False(await live.RequestSubscriptionAsync(25_000, OptionType.Call));
        Assert.Equal(0, broker.Calls);

        var day = clock.TodayIst;
        var instrument = new NiftySignal.Domain.Entities.Instrument
        { Token = "S", TradingSymbol = "NIFTY", Underlying = "NIFTY", InstrumentType = InstrumentType.Index, Exchange = Exchange.Nse, AsOfDate = day };
        var at = new DateTimeOffset(day.ToDateTime(new TimeOnly(11, 0)), Ist).ToUniversalTime();
        NiftySignal.Domain.Entities.Tick Px(decimal price, DateTimeOffset t) => new() { Token = "S", Exchange = Exchange.Nse, ExchangeTimestamp = t, ReceivedAt = t, LastPrice = price };
        live.RefreshQuoteUniverse([instrument], [], [Px(25_000, at)], day);
        Assert.Equal(25_000, live.SpotLtp);
        live.ApplyPushedTick(Px(24_000, at.AddMinutes(-30)));                           // older than what is shown: ignored, as live
        Assert.Equal(25_000, live.SpotLtp);

        clock.Apply(TimeSpan.FromDays(5) + TimeSpan.FromHours(1));                      // replay restarted earlier
        Assert.Null(live.SpotLtp);
        live.RefreshQuoteUniverse([instrument], [], [Px(24_000, at.AddMinutes(-30))], day);
        Assert.Equal(24_000, live.SpotLtp);
    }

    static async Task<string> RenderAsync<T>(IServiceCollection services) where T : IComponent
    {
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<T>()).ToHtmlString());
        return System.Net.WebUtility.HtmlDecode(html);
    }

    [Fact]
    public async Task Banner_IsAbsentNormally_AndShowsTheSimulatedTimeInReplay()
    {
        var normal = new ServiceCollection();
        normal.AddLogging();
        Assert.Equal(string.Empty, (await RenderAsync<ReplayBanner>(normal)).Trim());

        var replay = new ServiceCollection();
        replay.AddLogging();
        replay.AddSingleton<DashboardClock>(At(new DateTimeOffset(2026, 11, 23, 11, 5, 0, Ist)));
        var html = await RenderAsync<ReplayBanner>(replay);
        Assert.Contains("REPLAY MODE", html);
        Assert.Contains("Mon 23-Nov-2026 11:05:0", html);
    }

    [Fact]
    public async Task ObserverPanel_OffersTheSessionSelectorOnlyInReplay()
    {
        var today = IstDay(DateTimeOffset.UtcNow);
        var replayDay = today.AddDays(-5);
        var factory = await SeedSessionsAsync(replayDay.AddDays(-1), replayDay, today);

        ServiceCollection Services(DashboardClock? clock)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IDbContextFactory<AdaptiveObserverDbContext>>(factory);
            if (clock is not null) services.AddSingleton(clock);
            services.AddSingleton<AdaptiveObserverDataService>();
            services.AddSingleton<AdaptiveResearchService>();
            return services;
        }

        var normal = await RenderAsync<AdaptiveObserverPanel>(Services(null));
        Assert.DoesNotContain("replay-session", normal);

        var replay = await RenderAsync<AdaptiveObserverPanel>(Services(At(DateTimeOffset.UtcNow.AddDays(-5))));
        Assert.Contains("data-testid=\"replay-session\"", replay);
        Assert.Contains("Replay day (live)", replay);
        Assert.Contains(replayDay.AddDays(-1).ToString("ddd dd-MMM-yyyy", System.Globalization.CultureInfo.InvariantCulture), replay);
        Assert.DoesNotContain(today.ToString("ddd dd-MMM-yyyy", System.Globalization.CultureInfo.InvariantCulture), replay);
    }
}
