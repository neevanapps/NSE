using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain;
using NiftySignal.Domain.Enums;
using NiftySignal.Ingestion.FlatTrade;
using NiftySignal.Ingestion.FlatTrade.Connectivity;

namespace NiftySignal.Tests.Ingestion;

/// <summary>When a broker call may be made: before, during and after egress verification. Loopback only.</summary>
public partial class FlatTradeProxyTests
{
    static readonly Uri FakeFeed = new("ws://broker.invalid/feed");

    [Fact]
    public async Task NoBrokerConnection_BeforeTheFirstVerificationSucceeds()
    {
        var held = new Gate(1);
        await using var proxy = new FakeProxy { BeforeEgressAnswer = held.Wait };
        var (client, connectivity) = Client(Options(Proxy(proxy.Port)));
        using var socket = new ClientWebSocket();

        var rest = client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon());
        var feed = connectivity.ConnectAsync(socket, FakeFeed, Soon());
        await held.Reached;
        await Task.Delay(300);

        Assert.False(rest.IsCompleted);
        Assert.False(feed.IsCompleted);
        Assert.Empty(proxy.BrokerRequests);
        Assert.True(connectivity.Snapshot().BrokerBlocked);

        held.Release();
        await rest;
        await feed;
        Assert.Equal(2, proxy.BrokerRequests.Count());
        socket.Abort();
    }

    [Fact]
    public async Task FirstMismatch_BlocksNewCallsAtOnce_AndOnlyTheSecondClosesTheFeed()
    {
        var confirming = new Gate(3); // 1 startup, 2 first mismatch, 3 confirming check
        await using var proxy = new FakeProxy { BeforeEgressAnswer = confirming.Wait };
        var options = Options(Proxy(proxy.Port));
        var (client, connectivity) = Client(options);
        var gaps = new FakeGapRecorder();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var reader = Source(options, connectivity, gaps).ReadTicksAsync(stop.Token).GetAsyncEnumerator(stop.Token);
        Assert.True(await reader.MoveNextAsync());

        proxy.EgressAnswer = "203.0.113.9";
        var check = connectivity.VerifyEgressAsync(stop.Token);
        await confirming.Reached;

        var suspected = connectivity.Snapshot();
        Assert.Equal(FlatTradeProxyState.EgressMismatch, suspected.State);
        Assert.True(suspected.BrokerBlocked);
        Assert.False(suspected.MismatchConfirmed);
        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()));
        using var second = new ClientWebSocket();
        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => connectivity.ConnectAsync(second, FakeFeed, Soon()));
        Assert.Single(proxy.BrokerRequests); // only the feed opened before the mismatch

        proxy.PushTick.Release();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(101.5m, reader.Current.LastPrice);
        Assert.False(connectivity.MismatchToken.IsCancellationRequested);
        Assert.Empty(gaps.Reasons);

        var open = connectivity.MismatchToken;
        confirming.Release();
        Assert.False(await check);
        Assert.True(open.IsCancellationRequested);
        Assert.True(connectivity.Snapshot().MismatchConfirmed);

        var next = reader.MoveNextAsync().AsTask();
        while (gaps.Reasons.IsEmpty && !stop.IsCancellationRequested) await Task.Delay(50, stop.Token);
        Assert.Contains(gaps.Reasons, r => r.Contains("egress", StringComparison.OrdinalIgnoreCase));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
        Assert.Single(proxy.BrokerRequests);
    }

    [Fact]
    public async Task CheckServiceOutage_KeepsTheHealthyFeed_AndRecentVerificationStillAllowsCalls()
    {
        await using var proxy = new FakeProxy();
        var options = Options(Proxy(proxy.Port));
        var (client, connectivity) = Client(options);
        var gaps = new FakeGapRecorder();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var reader = Source(options, connectivity, gaps).ReadTicksAsync(stop.Token).GetAsyncEnumerator(stop.Token);
        Assert.True(await reader.MoveNextAsync());

        proxy.EgressStatus = 503;
        Assert.False(await connectivity.VerifyEgressAsync(stop.Token));
        Assert.False(await connectivity.VerifyEgressAsync(stop.Token));

        proxy.PushTick.Release();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(101.5m, reader.Current.LastPrice);
        Assert.Empty(gaps.Reasons);
        Assert.Single(proxy.BrokerRequests);
        var s = connectivity.Snapshot();
        Assert.Equal(FlatTradeProxyState.EgressCheckUnavailable, s.State);
        Assert.False(s.BrokerBlocked);
        Assert.Equal(2, s.FailedChecks);
        await client.GetQuotesAsync("tok", Exchange.Nse, "26000", stop.Token);
        stop.Cancel();
    }

    [Theory]
    [InlineData(900)]
    [InlineData(600)]
    public async Task StaleVerification_BlocksNewConnections_KeepsTheOpenFeed_AndAMatchRecovers(int maxAge)
    {
        var clock = new FakeClock();
        await using var proxy = new FakeProxy();
        var settings = Proxy(proxy.Port);
        settings.MaxVerificationAgeSeconds = maxAge;
        var options = Options(settings);
        var connectivity = new FlatTradeConnectivity(settings, time: clock);
        var client = new FlatTradeAuthClient(new HttpClient(connectivity.CreateHttpHandler()), Microsoft.Extensions.Options.Options.Create(options), connectivity);
        var gaps = new FakeGapRecorder();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var reader = Source(options, connectivity, gaps).ReadTicksAsync(stop.Token).GetAsyncEnumerator(stop.Token);
        Assert.True(await reader.MoveNextAsync());

        proxy.EgressStatus = 503;
        clock.Advance(TimeSpan.FromSeconds(maxAge - 1));
        await connectivity.VerifyEgressAsync(stop.Token);
        await client.GetQuotesAsync("tok", Exchange.Nse, "26000", stop.Token);

        clock.Advance(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", stop.Token));
        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => client.ExchangeRequestCodeForTokenAsync("code", stop.Token));
        using var second = new ClientWebSocket();
        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => connectivity.ConnectAsync(second, FakeFeed, stop.Token));
        Assert.Equal(FlatTradeProxyState.VerificationStale, connectivity.Snapshot().State);
        Assert.Equal(2, proxy.BrokerRequests.Count()); // the feed and the one quote made while fresh

        proxy.PushTick.Release();
        Assert.True(await reader.MoveNextAsync());
        Assert.Empty(gaps.Reasons);
        Assert.False(connectivity.MismatchToken.IsCancellationRequested);

        proxy.EgressStatus = 200;
        Assert.True(await connectivity.VerifyEgressAsync(stop.Token));
        await client.GetQuotesAsync("tok", Exchange.Nse, "26000", stop.Token);
        Assert.Equal(FlatTradeProxyState.Verified, connectivity.Snapshot().State);
        stop.Cancel();
    }

    [Fact]
    public async Task SettingTheClockBack_DoesNotExtendAVerification()
    {
        var clock = new FakeClock();
        await using var proxy = new FakeProxy();
        var connectivity = new FlatTradeConnectivity(Proxy(proxy.Port), time: clock);
        await connectivity.VerifyEgressAsync(Soon());

        clock.Advance(TimeSpan.FromMinutes(16));
        clock.Now -= TimeSpan.FromHours(1);

        Assert.True(connectivity.Snapshot().BrokerBlocked);
        Assert.Equal(FlatTradeProxyState.VerificationStale, connectivity.Snapshot().State);
    }

    [Fact]
    public async Task VerificationLostDuringTheHandshake_AbandonsTheSocket()
    {
        var upgrade = new Gate(1);
        await using var proxy = new FakeProxy { BeforeFeedUpgrade = () => upgrade.Wait(1) };
        var (_, connectivity) = Client(Options(Proxy(proxy.Port)));
        using var socket = new ClientWebSocket();

        var connect = connectivity.ConnectAsync(socket, FakeFeed, Soon());
        await upgrade.Reached;
        proxy.EgressAnswer = "203.0.113.9";
        await connectivity.VerifyEgressAsync(Soon());
        upgrade.Release();

        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => connect);
        Assert.NotEqual(WebSocketState.Open, socket.State);
    }

    [Fact]
    public async Task Monitor_RetriesAFailedStartupCheck_AndReportsRecovery()
    {
        await using var proxy = new FakeProxy();
        proxy.EgressSequence.Enqueue("not-an-address");
        proxy.EgressSequence.Enqueue("not-an-address");
        var (client, connectivity) = Client(Options(Proxy(proxy.Port)));
        var sink = new RecordingSink();
        using var monitor = new FlatTradeConnectivityMonitor(connectivity, [sink], NullLogger<FlatTradeConnectivityMonitor>.Instance)
        {
            RetryDelays = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100)],
        };
        var stop = Soon();

        await monitor.StartAsync(stop);
        while (!sink.Snapshots.Any(s => s.State == FlatTradeProxyState.Verified)) await Task.Delay(20, stop);
        await monitor.StopAsync(stop);

        Assert.Equal(3, proxy.Requests.Count);
        // A timer can wake early and publish the same state twice, so repeats are collapsed.
        Assert.Equal([(1, true), (2, true), (0, false)], sink.Snapshots.Select(s => (s.FailedChecks, s.BrokerBlocked)).Distinct());
        await client.GetQuotesAsync("tok", Exchange.Nse, "26000", stop);
    }

    [Fact]
    public void Monitor_RetriesAreBounded_AndNeverSlowerThanTheInterval()
    {
        var monitor = new FlatTradeConnectivityMonitor(new FlatTradeConnectivity(new FlatTradeProxyOptions()), [], NullLogger<FlatTradeConnectivityMonitor>.Instance);
        var interval = TimeSpan.FromSeconds(300);

        Assert.Equal([300, 5, 10, 20, 40, 60, 300, 300],
            Enumerable.Range(0, 8).Select(n => (int)monitor.NextCheckAfter(n, interval).TotalSeconds));
        Assert.Equal(TimeSpan.FromSeconds(30), monitor.NextCheckAfter(5, TimeSpan.FromSeconds(30)));
    }

    [Theory]
    [InlineData("proxy-down-at-startup")]
    [InlineData("proxy-down-after-verification")]
    [InlineData("credential-rejected")]
    [InlineData("check-unavailable")]
    [InlineData("mismatch")]
    [InlineData("stale")]
    [InlineData("invalid-configuration")]
    [InlineData("replay")]
    public async Task NoFailure_EverCausesADirectConnection(string failure)
    {
        using var broker = new DirectTrap();
        var clock = new FakeClock();
        await using var proxy = new FakeProxy();
        var settings = Proxy(proxy.Port);
        if (failure == "invalid-configuration") settings.Username = "";
        var options = Options(settings, $"http://127.0.0.1:{broker.Port}");
        var connectivity = new FlatTradeConnectivity(settings, replay: failure == "replay", time: clock);
        var client = new FlatTradeAuthClient(new HttpClient(connectivity.CreateHttpHandler()), Microsoft.Extensions.Options.Options.Create(options), connectivity);

        switch (failure)
        {
            case "proxy-down-at-startup": await proxy.DisposeAsync(); break;
            case "proxy-down-after-verification": await connectivity.VerifyEgressAsync(Soon()); await proxy.DisposeAsync(); break;
            case "credential-rejected": proxy.RejectCredentials = true; break;
            case "check-unavailable": proxy.EgressStatus = 503; break;
            case "mismatch": proxy.EgressAnswer = "203.0.113.9"; break;
            case "stale": await connectivity.VerifyEgressAsync(Soon()); clock.Advance(TimeSpan.FromHours(1)); break;
        }

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()));
        await Assert.ThrowsAnyAsync<Exception>(() => client.ExchangeRequestCodeForTokenAsync("code", Soon()));
        using var socket = new ClientWebSocket();
        await Assert.ThrowsAnyAsync<Exception>(() => connectivity.ConnectAsync(socket, new Uri(options.WebSocketUrl), Soon()));

        Assert.Equal(0, broker.Connections);
        Assert.Empty(proxy.BrokerRequests);
    }

    [Fact]
    public async Task ABrokerServerError_IsReportedApartFromProxyAndEgressState()
    {
        await using var proxy = new FakeProxy();
        var healthy = proxy.BrokerBody;
        proxy.BrokerStatus = 502;
        proxy.BrokerBody = "<html>bad gateway</html>";
        var (client, connectivity) = Client(Options(Proxy(proxy.Port)));

        await Assert.ThrowsAsync<FlatTradeTransientException>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()));
        var failed = connectivity.Snapshot();
        proxy.BrokerStatus = 200;
        proxy.BrokerBody = healthy;
        await client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon());

        Assert.Equal(FlatTradeProxyState.Verified, failed.State);
        Assert.False(failed.BrokerBlocked);
        Assert.NotNull(failed.BrokerFailureUtc);
        Assert.Null(connectivity.Snapshot().BrokerFailureUtc);
    }

    [Fact]
    public async Task EachProcess_VerifiesForItself()
    {
        await using var proxy = new FakeProxy();
        var host = new FlatTradeConnectivity(Proxy(proxy.Port));
        var dashboard = new FlatTradeConnectivity(Proxy(proxy.Port));

        await host.VerifyEgressAsync(Soon());

        Assert.False(host.Snapshot().BrokerBlocked);
        Assert.True(dashboard.Snapshot().BrokerBlocked);
        Assert.Null(FlatTradeConnectivityStore.SettingsDifference(dashboard.Snapshot(), host.Snapshot()));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("endpoint")]
    [InlineData("address")]
    public void DifferingHostAndDashboardSettings_AreNamed(string difference)
    {
        var host = Proxy(1000);
        var dashboard = Proxy(difference == "endpoint" ? 1001 : 1000);
        if (difference == "disabled") dashboard.Enabled = false;
        if (difference == "address") dashboard.ExpectedEgressIp = "2001:db8::1";

        Assert.NotNull(FlatTradeConnectivityStore.SettingsDifference(
            new FlatTradeConnectivity(dashboard).Snapshot(), new FlatTradeConnectivity(host).Snapshot()));
    }

    [Fact]
    public void HostAndDashboardExampleConfigurations_BindToTheSameValidSettings()
    {
        var host = Example("host");
        var dashboard = Example("dashboard");

        Assert.True(host.Enabled);
        Assert.Empty(host.Violations());
        Assert.Equal(900, host.MaxVerificationAgeSeconds);
        Assert.Equal(JsonSerializer.Serialize(host), JsonSerializer.Serialize(dashboard));
        Assert.Equal("proxy.example.invalid", host.Host); // sanitized: no real endpoint in the repository
    }

    [Theory]
    [InlineData(300)]
    [InlineData(0)]
    public void MaximumVerificationAge_MustExceedTheCheckInterval(int maxAge)
    {
        var settings = Proxy(1000);
        settings.MaxVerificationAgeSeconds = maxAge;

        Assert.Contains(settings.Violations(), v => v.Contains("MaxVerificationAgeSeconds", StringComparison.Ordinal));
        Assert.Equal(900, new FlatTradeProxyOptions().MaxVerificationAgeSeconds);
    }

    [Fact]
    public void HostAlerts_WhenAnUnavailableCheckActuallyBlocks()
    {
        var snapshot = new FlatTradeConnectivitySnapshot(
            FlatTradeProxyState.EgressCheckUnavailable, "", null, null, null, null, null, false, null, DateTimeOffset.UtcNow)
        {
            BrokerBlocked = true,
        };

        Assert.Contains("blocked", NiftySignal.Host.FlatTradeConnectivityHostSink.Describe(snapshot));
    }

    static FlatTradeProxyOptions Example(string process)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        var relative = Path.Combine("docs", "examples", $"flattrade-proxy.{process}.appsettings.example.json");
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative))) directory = directory.Parent;
        Assert.NotNull(directory);

        var options = new FlatTradeProxyOptions();
        new ConfigurationBuilder().AddJsonFile(Path.Combine(directory.FullName, relative)).Build()
            .GetSection("FlatTrade:Proxy").Bind(options);
        return options;
    }

    /// <summary>Holds the call with the given number until released; others pass straight through.</summary>
    sealed class Gate(int number)
    {
        readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reached => _reached.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public Task Wait(int call)
        {
            if (call != number) return Task.CompletedTask;
            _reached.TrySetResult();
            return _release.Task;
        }

        public void Release() => _release.TrySetResult();
    }

    /// <summary>Wall and monotonic time that move only when told to.</summary>
    sealed class FakeClock : TimeProvider
    {
        long _ticks;
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-11-30T04:30:00Z");

        public override DateTimeOffset GetUtcNow() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan by)
        {
            Now += by;
            _ticks += by.Ticks;
        }
    }

    sealed class RecordingSink : IFlatTradeConnectivitySink
    {
        public ConcurrentQueue<FlatTradeConnectivitySnapshot> Snapshots { get; } = new();

        public Task PublishAsync(FlatTradeConnectivitySnapshot snapshot, CancellationToken ct)
        {
            Snapshots.Enqueue(snapshot);
            return Task.CompletedTask;
        }
    }
}
