using System.Collections.Concurrent;
using System.Net.WebSockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NiftySignal.Domain;
using NiftySignal.Domain.Enums;
using NiftySignal.Ingestion.FlatTrade;
using NiftySignal.Ingestion.FlatTrade.Connectivity;

namespace NiftySignal.Tests.Ingestion;

/// <summary>All traffic here is loopback: nothing contacts FlatTrade or the proxy provider.</summary>
public partial class FlatTradeProxyTests
{
    const string Expected = "2001:db8::513";

    static FlatTradeProxyOptions Proxy(int port) => new()
    {
        Enabled = true,
        Host = "127.0.0.1",
        Port = port,
        Username = FakeProxy.User,
        Password = FakeProxy.Password,
        ExpectedEgressIp = Expected,
        EgressCheckUrl = "http://ipcheck.invalid/ip",
        EgressCheckTimeoutSeconds = 5,
        ConnectTimeoutSeconds = 5,
    };

    static FlatTradeOptions Options(FlatTradeProxyOptions proxy, string broker = "http://broker.invalid") => new()
    {
        UserId = "u",
        ApiKey = "app-key-value",
        ApiSecret = "app-secret-value",
        RestBaseUrl = broker + "/api/",
        TokenExchangeUrl = broker + "/trade/apitoken",
        WebSocketUrl = broker.Replace("http", "ws", StringComparison.Ordinal) + "/feed",
        Proxy = proxy,
    };

    static (FlatTradeAuthClient Client, FlatTradeConnectivity Connectivity) Client(FlatTradeOptions options, bool replay = false)
    {
        var connectivity = new FlatTradeConnectivity(options.Proxy, replay);
        return (new FlatTradeAuthClient(new HttpClient(connectivity.CreateHttpHandler()), Microsoft.Extensions.Options.Options.Create(options), connectivity), connectivity);
    }

    static CancellationToken Soon(int seconds = 20) => new CancellationTokenSource(TimeSpan.FromSeconds(seconds)).Token;

    [Fact]
    public async Task EveryRestCall_TravelsThroughTheProxy_WithCredentials()
    {
        await using var proxy = new FakeProxy();
        var (client, connectivity) = Client(Options(Proxy(proxy.Port)));

        await client.ExchangeRequestCodeForTokenAsync("code", Soon());
        await client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon());
        proxy.BrokerStatus = 200;
        await client.SearchScripAsync("tok", Exchange.Nfo, "NIFTY", Soon());
        proxy.BrokerBody = """{"stat":"Ok","values":[]}""";
        await client.GetOptionChainAsync("tok", Exchange.Nfo, "NIFTY", 100m, 2, Soon());

        Assert.Equal(
            ["/trade/apitoken", "/api/GetQuotes", "/api/SearchScrip", "/api/GetOptionChain"],
            proxy.BrokerRequests.Select(r => new Uri(r.Split(' ')[1]).AbsolutePath));
        Assert.All(proxy.BrokerRequests, r => Assert.Contains("broker.invalid", r));
        Assert.Equal(FlatTradeProxyState.Verified, connectivity.Snapshot().State);
    }

    [Fact]
    public async Task TheSharedRegistration_UsesTheProxy_AndTakesThePasswordFromTheEnvironmentSetting()
    {
        await using var proxy = new FakeProxy();
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [FlatTradeProxyOptions.PasswordVariable] = FakeProxy.Password,
        });
        var configured = Proxy(proxy.Port);
        configured.Password = "";
        builder.Services.AddSingleton<IOptions<FlatTradeOptions>>(Microsoft.Extensions.Options.Options.Create(Options(configured)));
        builder.Services.AddFlatTradeBrokerClient();
        using var host = builder.Build();

        await using var scope = host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<FlatTradeAuthClient>().GetQuotesAsync("tok", Exchange.Nse, "26000", Soon());

        Assert.Single(proxy.BrokerRequests);
    }

    [Fact]
    public async Task HttpsDestination_IsTunnelled_AndAnUntrustedCertificateIsRejected()
    {
        await using var proxy = new FakeProxy { UntrustedTls = true };
        var (client, _) = Client(Options(Proxy(proxy.Port), "https://broker.invalid"));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()));

        Assert.Contains(proxy.BrokerRequests, r => r.StartsWith("CONNECT broker.invalid:443", StringComparison.Ordinal));
        Assert.Equal(HttpRequestError.SecureConnectionError, error.HttpRequestError);
        Assert.False(proxy.TlsHandshakeCompleted);
    }

    [Fact]
    public async Task ProxyDown_NeverReachesTheDestinationDirectly()
    {
        using var broker = new DirectTrap();
        int deadPort;
        await using (var gone = new FakeProxy()) deadPort = gone.Port;
        var (client, connectivity) = Client(Options(Proxy(deadPort), $"http://127.0.0.1:{broker.Port}"));

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()));

        Assert.Equal(0, broker.Connections);
        Assert.Equal(FlatTradeProxyState.ProxyTransportFailure, connectivity.Snapshot().State);
    }

    [Fact]
    public async Task LoopbackDestination_IsNotBypassed()
    {
        using var broker = new DirectTrap();
        await using var proxy = new FakeProxy();
        var (client, _) = Client(Options(Proxy(proxy.Port), $"http://127.0.0.1:{broker.Port}"));

        await client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon());

        Assert.Single(proxy.BrokerRequests);
        Assert.Equal(0, broker.Connections);
    }

    [Fact]
    public async Task RejectedProxyCredential_IsAProxyFailure_NotADirectCall()
    {
        using var broker = new DirectTrap();
        await using var proxy = new FakeProxy { RejectCredentials = true };
        var (client, connectivity) = Client(Options(Proxy(proxy.Port), $"http://127.0.0.1:{broker.Port}"));

        var error = await Assert.ThrowsAnyAsync<Exception>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()));

        Assert.Equal(0, broker.Connections);
        Assert.Equal(FlatTradeProxyState.ProxyTransportFailure, connectivity.Snapshot().State);
        Assert.DoesNotContain(FakeProxy.Password, error.ToString());
        Assert.DoesNotContain(FakeProxy.Password, connectivity.Snapshot().ToString());
    }

    [Theory]
    [InlineData("password")]
    [InlineData("host")]
    [InlineData("port")]
    [InlineData("ip")]
    public async Task InvalidConfiguration_BlocksRestAndWebSocket(string broken)
    {
        using var broker = new DirectTrap();
        await using var proxy = new FakeProxy();
        var settings = Proxy(proxy.Port);
        if (broken == "password") settings.Password = "";
        if (broken == "host") settings.Host = "http://wrong/";
        if (broken == "port") settings.Port = 0;
        if (broken == "ip") settings.ExpectedEgressIp = "not-an-ip";
        var (client, connectivity) = Client(Options(settings, $"http://127.0.0.1:{broker.Port}"));

        var rest = await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()));
        using var socket = new ClientWebSocket();
        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => connectivity.ConnectAsync(socket, new Uri($"ws://127.0.0.1:{broker.Port}/feed"), Soon()));

        Assert.True(rest.IsPermanent);
        Assert.Equal(0, broker.Connections);
        Assert.Empty(proxy.Requests);
        Assert.Equal(FlatTradeProxyState.ConfigurationInvalid, connectivity.Snapshot().State);
    }

    [Fact]
    public async Task ConfirmedMismatch_BlocksBrokerCalls_AndOnlyAMatchClearsIt()
    {
        await using var proxy = new FakeProxy { EgressAnswer = "203.0.113.9" };
        var (client, connectivity) = Client(Options(Proxy(proxy.Port)));

        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()));
        Assert.Equal(FlatTradeProxyState.EgressMismatch, connectivity.Snapshot().State);
        Assert.Equal(2, proxy.Requests.Count); // two checks, no broker request

        proxy.EgressStatus = 503;
        await connectivity.VerifyEgressAsync(Soon());
        Assert.Equal(FlatTradeProxyState.EgressMismatch, connectivity.Snapshot().State);

        proxy.EgressStatus = 200;
        proxy.EgressAnswer = "2001:0db8:0000:0000:0000:0000:0000:0513"; // same address, long form
        await connectivity.VerifyEgressAsync(Soon());
        await client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon());
        Assert.Equal(FlatTradeProxyState.Verified, connectivity.Snapshot().State);
    }

    [Fact]
    public async Task OneOddAnswer_IsNotAConfirmedMismatch()
    {
        await using var proxy = new FakeProxy();
        proxy.EgressSequence.Enqueue("203.0.113.9");
        var (_, connectivity) = Client(Options(Proxy(proxy.Port)));

        await connectivity.VerifyEgressAsync(Soon());

        Assert.Equal(FlatTradeProxyState.Verified, connectivity.Snapshot().State);
    }

    [Theory]
    [InlineData(503, "2001:db8::513")]
    [InlineData(200, "<html>captcha</html>")]
    public async Task InitialCheckFailure_BlocksTheBroker_UntilACheckSucceeds(int status, string body)
    {
        await using var proxy = new FakeProxy { EgressStatus = status, EgressAnswer = body };
        var (client, connectivity) = Client(Options(Proxy(proxy.Port)));

        var blocked = await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()));
        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => client.ExchangeRequestCodeForTokenAsync("code", Soon()));
        using var socket = new ClientWebSocket();
        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => connectivity.ConnectAsync(socket, new Uri("ws://broker.invalid/feed"), Soon()));

        Assert.False(blocked.IsPermanent);
        Assert.Contains(nameof(FlatTradeProxyState.EgressCheckUnavailable), blocked.Message);
        Assert.Empty(proxy.BrokerRequests);
        Assert.Single(proxy.Requests); // later calls do not re-run the check; the monitor does
        var failed = connectivity.Snapshot();
        Assert.True(failed.BrokerBlocked);
        Assert.Equal(1, failed.FailedChecks);
        Assert.Null(failed.LastVerifiedUtc);
        Assert.False(connectivity.MismatchToken.IsCancellationRequested);

        proxy.EgressStatus = 200;
        proxy.EgressAnswer = Expected;
        Assert.True(await connectivity.VerifyEgressAsync(Soon()));
        await client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon());

        Assert.Single(proxy.BrokerRequests);
        Assert.False(connectivity.Snapshot().BrokerBlocked);
        Assert.Equal(0, connectivity.Snapshot().FailedChecks);
    }

    [Fact]
    public async Task Feed_ConnectsThroughTheProxy_AndSoDoesEveryReconnect()
    {
        await using var proxy = new FakeProxy { CloseFeedAfterTick = true };
        var options = Options(Proxy(proxy.Port));
        var connectivity = new FlatTradeConnectivity(options.Proxy);
        var source = Source(options, connectivity, new FakeGapRecorder());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var ticks = 0;
        await foreach (var tick in source.ReadTicksAsync(stop.Token))
        {
            Assert.Equal(100.5m, tick.LastPrice);
            if (++ticks == 3) break;
        }
        stop.Cancel();

        Assert.True(proxy.BrokerRequests.Count(r => r.Contains("broker.invalid", StringComparison.Ordinal)) >= 3);
        Assert.NotNull(connectivity.Snapshot().LastMarketDataUtc);
    }

    [Fact]
    public async Task Feed_WithTheProxyDown_RecordsGaps_AndNeverConnectsDirectly()
    {
        using var broker = new DirectTrap();
        int deadPort;
        await using (var gone = new FakeProxy()) deadPort = gone.Port;
        var options = Options(Proxy(deadPort), $"http://127.0.0.1:{broker.Port}");
        var gaps = new FakeGapRecorder();
        // No shared instance passed: the source must still build a proxied one from its options.
        var source = Source(options, null, gaps);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(9));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in source.ReadTicksAsync(stop.Token)) { }
        });

        Assert.NotEmpty(gaps.Reasons);
        Assert.Equal(0, broker.Connections);
        Assert.All(gaps.Reasons, r => Assert.DoesNotContain(FakeProxy.Password, r));
    }

    [Fact]
    public async Task ConfirmedMismatch_ClosesAnOpenFeed()
    {
        await using var proxy = new FakeProxy();
        var options = Options(Proxy(proxy.Port));
        var connectivity = new FlatTradeConnectivity(options.Proxy);
        var gaps = new FakeGapRecorder();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var reader = Source(options, connectivity, gaps).ReadTicksAsync(stop.Token).GetAsyncEnumerator(stop.Token);
        Assert.True(await reader.MoveNextAsync());

        proxy.EgressAnswer = "203.0.113.9";
        await connectivity.VerifyEgressAsync(stop.Token);
        var next = reader.MoveNextAsync().AsTask();
        while (gaps.Reasons.IsEmpty && !stop.IsCancellationRequested) await Task.Delay(50, stop.Token);

        Assert.Contains(gaps.Reasons, r => r.Contains("egress", StringComparison.OrdinalIgnoreCase));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
        Assert.Single(proxy.BrokerRequests); // blocked: no reconnect reached the broker
    }

    [Fact]
    public async Task Cancellation_StopsAHangingProxyCallPromptly()
    {
        await using var proxy = new FakeProxy { Hang = true };
        var (client, _) = Client(Options(Proxy(proxy.Port)));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var started = DateTime.UtcNow;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", cts.Token));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task Replay_ContactsNeitherTheBrokerNorTheProxy()
    {
        using var broker = new DirectTrap();
        await using var proxy = new FakeProxy();
        var options = Options(Proxy(proxy.Port), $"http://127.0.0.1:{broker.Port}");
        var (client, connectivity) = Client(options, replay: true);

        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()));
        using var socket = new ClientWebSocket();
        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => connectivity.ConnectAsync(socket, new Uri(options.WebSocketUrl), Soon()));
        await connectivity.VerifyEgressAsync(Soon());
        using var monitor = new FlatTradeConnectivityMonitor(connectivity, [], NullLogger<FlatTradeConnectivityMonitor>.Instance);
        await monitor.StartAsync(Soon());
        await monitor.StopAsync(Soon());

        Assert.Empty(proxy.Requests);
        Assert.Equal(0, broker.Connections);
    }

    [Fact]
    public async Task DisabledProxy_KeepsTheDefaultBehaviour()
    {
        var connectivity = new FlatTradeConnectivity(new FlatTradeProxyOptions());
        using var handler = connectivity.CreateHttpHandler();
        using var socket = new ClientWebSocket();

        await connectivity.ConfigureWebSocketAsync(socket, Soon());

        var plain = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.Null(plain.Proxy);
        Assert.True(plain.AllowAutoRedirect);
        Assert.Equal(FlatTradeProxyState.Disabled, connectivity.Snapshot().State);
        Assert.Empty(new FlatTradeProxyOptions().Violations());
    }

    [Fact]
    public void ProxyEnabled_ClientBuiltOutsideTheRegistration_IsRefused() =>
        Assert.Throws<InvalidOperationException>(() =>
            new FlatTradeAuthClient(new HttpClient(), Microsoft.Extensions.Options.Options.Create(Options(Proxy(1)))));

    [Theory]
    [InlineData("""{"stat":"Not_Ok","emsg":"Session Expired : Invalid Session Key abcdef0123456789abcdef0123456789","leak":"BODYMARKER"}""", 200)]
    [InlineData("<html>BODYMARKER</html>", 502)]
    public async Task BrokerErrors_NeverRepeatTheBody(string body, int status)
    {
        await using var proxy = new FakeProxy { BrokerBody = body, BrokerStatus = status };
        var (client, connectivity) = Client(Options(Proxy(proxy.Port)));

        var quotes = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()));
        var login = await Assert.ThrowsAnyAsync<InvalidOperationException>(() => client.ExchangeRequestCodeForTokenAsync("code", Soon()));

        foreach (var text in new[] { quotes.ToString(), login.ToString() })
        {
            Assert.DoesNotContain("BODYMARKER", text);
            Assert.DoesNotContain("abcdef0123456789", text);
        }
        Assert.Equal(status >= 500, quotes is FlatTradeTransientException);
        Assert.Equal(FlatTradeProxyState.Verified, connectivity.Snapshot().State); // a broker rejection is not a proxy fault
        if (status == 200) Assert.NotNull(connectivity.Snapshot().BrokerAuthFailureUtc);
    }

    [Theory]
    [InlineData("see https://auth.flattrade.in/?app_key=abc123", "app_key")]
    [InlineData("request_code=XYZ987 rejected", "XYZ987")]
    [InlineData("bad jKey: s3cr3t", "s3cr3t")]
    public void Sanitize_RemovesUrlsAndNamedSecrets(string message, string secret) =>
        Assert.DoesNotContain(secret, FlatTradeRedaction.Sanitize(message));

    [Fact]
    public async Task Logs_NeverContainTheProxyCredential()
    {
        var log = new CapturingLogger();
        await using var proxy = new FakeProxy { RejectCredentials = true };
        var connectivity = new FlatTradeConnectivity(Proxy(proxy.Port), logger: log);

        await connectivity.VerifyEgressAsync(Soon());

        Assert.Equal(FlatTradeProxyState.ProxyTransportFailure, connectivity.Snapshot().State);
        Assert.NotEmpty(log.Messages);
        Assert.All(log.Messages, m =>
        {
            Assert.DoesNotContain(FakeProxy.Password, m);
            Assert.DoesNotContain(FakeProxy.User, m);
        });
    }

    [Theory]
    [InlineData("2026-11-30T04:30:00Z", true)]  // Monday 10:00 IST
    [InlineData("2026-11-30T03:00:00Z", false)] // Monday 08:30 IST, before the session
    [InlineData("2026-11-28T04:30:00Z", false)] // Saturday
    public void Staleness_IsReportedOnlyDuringTheSession(string nowUtc, bool stale)
    {
        var time = new MovableTime(DateTimeOffset.Parse(nowUtc).AddMinutes(-5));
        var connectivity = new FlatTradeConnectivity(new FlatTradeProxyOptions(), time: time);
        connectivity.ReportFeedExpected(true);
        connectivity.ReportMarketData();
        time.Now = DateTimeOffset.Parse(nowUtc);

        Assert.Equal(stale, connectivity.Snapshot().MarketDataStale);
        connectivity.ReportMarketData();
        Assert.False(connectivity.Snapshot().MarketDataStale);
    }

    [Fact]
    public async Task StartupRetry_RecoversFromTransientFailures()
    {
        var calls = 0;
        var waits = new List<TimeSpan>();
        var result = await FlatTradeStartupRetry.ExecuteAsync(
            _ => ++calls < 3 ? throw new HttpRequestException("down") : Task.FromResult(7),
            FlatTradeStartupRetry.DefaultDelays, (_, _, _) => Task.CompletedTask, default,
            (delay, _) => { waits.Add(delay); return Task.CompletedTask; });

        Assert.Equal(7, result);
        Assert.Equal(FlatTradeStartupRetry.DefaultDelays.Take(2), waits);
    }

    [Theory]
    [InlineData(true, 10)]
    [InlineData(false, 1)]
    public async Task StartupRetry_IsBounded_AndDoesNotRetryPermanentFailures(bool transient, int expectedCalls)
    {
        var calls = 0;
        await Assert.ThrowsAnyAsync<Exception>(() => FlatTradeStartupRetry.ExecuteAsync<int>(
            _ => { calls++; throw transient ? new FlatTradeTransientException("502") : new FlatTradeConnectivityException("bad config", isPermanent: true); },
            FlatTradeStartupRetry.DefaultDelays, (_, _, _) => Task.CompletedTask, default, (_, _) => Task.CompletedTask));

        Assert.Equal(expectedCalls, calls);
    }

    [Fact]
    public async Task StartupRetry_ContinuesAtTheLastDelay_WhileTheCallerSaysSo()
    {
        var calls = 0;
        var waits = new List<TimeSpan>();
        await Assert.ThrowsAsync<FlatTradeTransientException>(() => FlatTradeStartupRetry.ExecuteAsync<int>(
            _ => { calls++; throw new FlatTradeTransientException("502"); },
            FlatTradeStartupRetry.DefaultDelays, (_, _, _) => Task.CompletedTask, default,
            (delay, _) => { waits.Add(delay); return Task.CompletedTask; },
            keepTrying: () => calls < 25)); // stands for "the market has not closed"

        Assert.Equal(25, calls);
        Assert.All(waits.Skip(FlatTradeStartupRetry.DefaultDelays.Count), w => Assert.Equal(TimeSpan.FromSeconds(60), w));
    }

    [Fact]
    public async Task StartupRetry_NeverContinuesAPermanentFailure()
    {
        var calls = 0;
        await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => FlatTradeStartupRetry.ExecuteAsync<int>(
            _ => { calls++; throw new FlatTradeConnectivityException("bad config", isPermanent: true); },
            FlatTradeStartupRetry.DefaultDelays, (_, _, _) => Task.CompletedTask, default, (_, _) => Task.CompletedTask,
            keepTrying: () => true));

        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(401)]
    [InlineData(429)]
    [InlineData(502)]
    public async Task ANonSuccessStatus_IsNeverAccepted_EvenWithAnOkBody(int status)
    {
        await using var proxy = new FakeProxy
        {
            BrokerStatus = status,
            BrokerBody = """{"stat":"Ok","lp":"100.5","token":"session-token","client":"CLIENT","values":[]}""",
        };
        var (client, _) = Client(Options(Proxy(proxy.Port)));
        Func<Task>[] calls =
        [
            () => client.ExchangeRequestCodeForTokenAsync("code", Soon()),
            () => client.GetQuotesAsync("tok", Exchange.Nse, "26000", Soon()),
            () => client.SearchScripAsync("tok", Exchange.Nfo, "NIFTY", Soon()),
            () => client.GetOptionChainAsync("tok", Exchange.Nfo, "NIFTY", 100m, 2, Soon()),
        ];

        foreach (var call in calls)
        {
            var error = await Assert.ThrowsAnyAsync<InvalidOperationException>(call);
            Assert.Contains($"HTTP {status}", error.Message);
            Assert.Equal(status != 401, error is FlatTradeTransientException);
        }
    }

    [Theory]
    [InlineData(FlatTradeProxyState.Verified, false)]
    [InlineData(FlatTradeProxyState.EgressCheckUnavailable, false)]
    [InlineData(FlatTradeProxyState.EgressMismatch, true)]
    [InlineData(FlatTradeProxyState.ProxyTransportFailure, true)]
    [InlineData(FlatTradeProxyState.ConfigurationInvalid, true)]
    [InlineData(FlatTradeProxyState.VerificationStale, true)]
    public void HostAlerts_OnlyForRealConnectivityProblems(FlatTradeProxyState state, bool alerts)
    {
        var snapshot = new FlatTradeConnectivitySnapshot(state, "", null, null, null, null, null, false, null, DateTimeOffset.UtcNow);

        Assert.Equal(alerts, NiftySignal.Host.FlatTradeConnectivityHostSink.Describe(snapshot).Length > 0);
    }

    static FlatTradeTickSource Source(FlatTradeOptions options, FlatTradeConnectivity? connectivity, FakeGapRecorder gaps) =>
        new(options, "u", "tok", [(Exchange.Nse, "26000")], gaps, NullLogger<FlatTradeTickSource>.Instance, connectivity);

    sealed class MovableTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    sealed class CapturingLogger : ILogger<FlatTradeConnectivity>
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Enqueue(formatter(state, exception) + exception);
    }
}
