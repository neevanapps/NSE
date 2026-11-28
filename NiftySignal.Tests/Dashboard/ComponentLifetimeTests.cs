using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Dashboard.Components.Dashboard;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain.Configuration;
using NiftySignal.Ingestion.FlatTrade;
using NiftySignal.Persistence;
using NiftySignal.VolumeBarData;

namespace NiftySignal.Tests.Dashboard;

/// <summary>
/// Panel disposal (page closed, navigation away, end of the request scope). The DI scope is already marked disposed while its components are being disposed, so nothing a panel
/// leaves running may ask the provider for a service, and no loop, timer or subscription may start or survive after disposal.
/// </summary>
public class ComponentLifetimeTests
{
    static readonly TimeSpan Ist = TimeSpan.FromHours(5.5);
    static readonly TimeSpan SeveralHeaderTicks = TimeSpan.FromMilliseconds(1300);       // the Adaptive panel polls every 500 ms

    /// <summary>Counts context creations; the first creation can be held open to dispose a panel in the middle of its initial load.</summary>
    sealed class Gate
    {
        readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Hold;
        public int Calls;
        public Task Entered => _entered.Task;
        public void Release() => _release.TrySetResult();

        public async Task PassAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            _entered.TrySetResult();
            if (Hold) await _release.Task.WaitAsync(ct);
        }
    }

    sealed class ObserverFactory(Gate gate) : IDbContextFactory<AdaptiveObserverDbContext>
    {
        readonly DbContextOptions<AdaptiveObserverDbContext> _o = new DbContextOptionsBuilder<AdaptiveObserverDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        public AdaptiveObserverDbContext CreateDbContext() => new(_o);
        public async Task<AdaptiveObserverDbContext> CreateDbContextAsync(CancellationToken ct = default) { await gate.PassAsync(ct); return CreateDbContext(); }
    }

    sealed class SourceFactory(Gate gate) : IDbContextFactory<NiftySignalDbContext>
    {
        readonly DbContextOptions<NiftySignalDbContext> _o = new DbContextOptionsBuilder<NiftySignalDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        public NiftySignalDbContext CreateDbContext() => new(_o);
        public async Task<NiftySignalDbContext> CreateDbContextAsync(CancellationToken ct = default) { await gate.PassAsync(ct); return CreateDbContext(); }
    }

    sealed class VolumeFactory(Gate gate) : IDbContextFactory<VolumeBarDbContext>
    {
        readonly DbContextOptions<VolumeBarDbContext> _o = new DbContextOptionsBuilder<VolumeBarDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        public VolumeBarDbContext CreateDbContext() => new(_o);
        public async Task<VolumeBarDbContext> CreateDbContextAsync(CancellationToken ct = default) { await gate.PassAsync(ct); return CreateDbContext(); }
    }

    sealed class Pricing : IOptionsMonitor<PricingOptions>
    {
        public PricingOptions CurrentValue { get; } = new();
        public PricingOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PricingOptions, string?> listener) => null;
    }

    sealed class NoJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new InvalidOperationException("no browser in tests");
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<TValue>(identifier, args);
    }

    /// <summary>The scope as a component sees it: after <see cref="Disposed"/> every lookup fails exactly as a disposed scope does, and is counted.</summary>
    sealed class Scope(IServiceProvider inner) : IServiceProvider
    {
        public volatile bool Disposed;
        public int LateLookups;

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IServiceProvider)) return this;
            if (!Disposed) return inner.GetService(serviceType);
            Interlocked.Increment(ref LateLookups);
            throw new ObjectDisposedException(nameof(IServiceProvider));
        }
    }

    sealed class Capture : IComponentActivator
    {
        public IComponent? Created;
        public IComponent CreateInstance(Type componentType)
        {
            var component = (IComponent)Activator.CreateInstance(componentType)!;
            Created ??= component;                       // the panel under test is the root, created before its children
            return component;
        }
    }

    static async Task<(ServiceCollection Services, Capture Capture)> AdaptiveServicesAsync(Gate gate)
    {
        var factory = new ObserverFactory(gate);
        await using (var db = factory.CreateDbContext())
        {
            var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.ToOffset(Ist).DateTime);
            db.Sessions.Add(new AdaptiveSessionStateRow
            {
                Id = 1, TradeDate = today, ModelVersion = "adaptive-fixed13650-v1", SourceBranch = "t", SourceCommitSha = "t", BuildUtc = DateTimeOffset.UtcNow, FutureToken = "F", FutureSymbol = "F",
                FutureExpiry = today.AddDays(20), OpeningWindowStartUtc = DateTimeOffset.UtcNow, OpeningWindowEndUtc = DateTimeOffset.UtcNow, EstimatorName = "x", CreatedAtUtc = DateTimeOffset.UtcNow, BaseBarVolume = 13_650,
            });
            db.Runtime.Add(new AdaptiveObserverRuntimeRow { SessionId = 1, RuntimeStatus = AdaptiveRuntimeStatus.Live, LastHeartbeatUtc = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var capture = new Capture();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IComponentActivator>(capture);
        services.AddSingleton<IDbContextFactory<AdaptiveObserverDbContext>>(factory);
        services.AddSingleton<AdaptiveObserverDataService>();
        services.AddSingleton<AdaptiveResearchService>();
        return (services, capture);
    }

    static Task DisposeOnRendererAsync(HtmlRenderer renderer, IComponent component) => renderer.Dispatcher.InvokeAsync(async () =>
    {
        if (component is IAsyncDisposable a) await a.DisposeAsync();
        else ((IDisposable)component).Dispose();
    });

    static object? Field(object target, string name) =>
        (target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) ?? throw new InvalidOperationException($"no field {name}")).GetValue(target);

    [Fact]
    public async Task AdaptivePanel_HeaderLoop_NeverAsksTheDisposedScope_AndStopsWithThePanel()
    {
        var gate = new Gate();
        var (services, capture) = await AdaptiveServicesAsync(gate);
        await using var provider = services.BuildServiceProvider();
        var scope = new Scope(provider);
        await using var renderer = new HtmlRenderer(scope, NullLoggerFactory.Instance);
        await renderer.Dispatcher.InvokeAsync(async () => await renderer.RenderComponentAsync<AdaptiveObserverPanel>());
        var panel = capture.Created!;

        scope.Disposed = true;                          // end of the scope: it is marked disposed first, the components are disposed afterwards
        await Task.Delay(SeveralHeaderTicks);
        await DisposeOnRendererAsync(renderer, panel);

        Assert.Equal(0, scope.LateLookups);
        var reads = Volatile.Read(ref gate.Calls);
        await Task.Delay(SeveralHeaderTicks);
        Assert.Equal(reads, Volatile.Read(ref gate.Calls));
    }

    [Fact]
    public async Task AdaptivePanel_DisposedDuringItsInitialLoad_StartsNoLoop()
    {
        var gate = new Gate();
        var (services, capture) = await AdaptiveServicesAsync(gate);
        gate.Hold = true;
        await using var provider = services.BuildServiceProvider();
        var scope = new Scope(provider);
        await using var renderer = new HtmlRenderer(scope, NullLoggerFactory.Instance);
        var render = renderer.Dispatcher.InvokeAsync(async () => await renderer.RenderComponentAsync<AdaptiveObserverPanel>());
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        var panel = capture.Created!;

        await DisposeOnRendererAsync(renderer, panel).WaitAsync(TimeSpan.FromSeconds(10));
        scope.Disposed = true;
        gate.Release();
        await render.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(Field(panel, "_headerLoop"));
        var reads = Volatile.Read(ref gate.Calls);
        await Task.Delay(SeveralHeaderTicks);
        Assert.Equal(reads, Volatile.Read(ref gate.Calls));
        Assert.Equal(0, scope.LateLookups);
    }

    [Fact]
    public async Task AdaptivePanel_SelectorEventsArrivingAfterDisposal_DoNothing()
    {
        var gate = new Gate();
        var (services, capture) = await AdaptiveServicesAsync(gate);
        await using var provider = services.BuildServiceProvider();
        var scope = new Scope(provider);
        await using var renderer = new HtmlRenderer(scope, NullLoggerFactory.Instance);
        await renderer.Dispatcher.InvokeAsync(async () => await renderer.RenderComponentAsync<AdaptiveObserverPanel>());
        var panel = capture.Created!;
        await DisposeOnRendererAsync(renderer, panel);
        scope.Disposed = true;
        var reads = Volatile.Read(ref gate.Calls);

        foreach (var (name, value) in new[] { ("OnStrikeChosen", "25000"), ("OnAutoFollowChanged", "true"), ("OnHistorySessionChosen", "1") })
        {
            var method = panel.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
            await renderer.Dispatcher.InvokeAsync(() => (Task)method.Invoke(panel, [new ChangeEventArgs { Value = value }])!);
        }

        Assert.Equal(reads, Volatile.Read(ref gate.Calls));
        Assert.Equal(0, scope.LateLookups);
    }

    static async Task DisposedDuringInitialLoad_LeavesNoTimer<T>(Action<ServiceCollection, Gate> register, string timerField) where T : IComponent
    {
        var gate = new Gate { Hold = true };
        var capture = new Capture();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IComponentActivator>(capture);
        register(services, gate);
        await using var provider = services.BuildServiceProvider();
        var scope = new Scope(provider);
        await using var renderer = new HtmlRenderer(scope, NullLoggerFactory.Instance);
        var render = renderer.Dispatcher.InvokeAsync(async () => await renderer.RenderComponentAsync<T>());
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        var panel = capture.Created!;

        await DisposeOnRendererAsync(renderer, panel).WaitAsync(TimeSpan.FromSeconds(10));
        scope.Disposed = true;
        gate.Release();
        await render.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Null(Field(panel, timerField));
        Assert.Equal(0, scope.LateLookups);
    }

    static void RegisterScorePanel(ServiceCollection services, Gate gate)
    {
        services.AddSingleton<IDbContextFactory<VolumeBarDbContext>>(new VolumeFactory(gate));
        services.AddSingleton<IJSRuntime, NoJs>();
    }

    [Fact]
    public Task FuturesCrossoverPanel_DisposedDuringItsInitialLoad_LeavesNoTimer() =>
        DisposedDuringInitialLoad_LeavesNoTimer<LiveFuturesCrossoverPanel>(RegisterScorePanel, "_timer");

    [Fact]
    public Task OptionsScorePanel_DisposedDuringItsInitialLoad_LeavesNoTimer() =>
        DisposedDuringInitialLoad_LeavesNoTimer<LiveOptionsScorePanel>(RegisterScorePanel, "_timer");

    [Fact]
    public Task LiveQuotePanel_DisposedDuringItsInitialLoad_LeavesNoTimer() =>
        DisposedDuringInitialLoad_LeavesNoTimer<LiveQuotePanel>((services, gate) =>
        {
            services.AddSingleton<IDbContextFactory<NiftySignalDbContext>>(new SourceFactory(gate));
            services.AddSingleton<IJSRuntime, NoJs>();
            services.AddSingleton(_ => new LiveDataService(new SourceFactory(new Gate()),
                new FlatTradeAuthClient(new HttpClient(), Options.Create(new FlatTradeOptions { UserId = "t", ApiKey = "t", ApiSecret = "t" })), new Pricing(),
                NullLogger<LiveDataService>.Instance, startPolling: false));
        }, "_tick");
}
