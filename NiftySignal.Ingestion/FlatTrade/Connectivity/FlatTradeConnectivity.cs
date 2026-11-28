using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NiftySignal.Domain;

namespace NiftySignal.Ingestion.FlatTrade.Connectivity;

/// <summary>A broker call was refused or could not be made because of the proxy. Never carries a credential.</summary>
public sealed class FlatTradeConnectivityException(string message, bool isPermanent = false, Exception? inner = null)
    : InvalidOperationException(message, inner)
{
    /// <summary>True when retrying cannot help without a configuration change.</summary>
    public bool IsPermanent { get; } = isPermanent;
}

/// <summary>
/// The single place that decides how this process reaches FlatTrade. With the proxy enabled every HTTP request and
/// every WebSocket handshake made through it uses the configured proxy: there is no direct fallback and the proxy is
/// never bypassed. A new broker call is made only while the expected egress address has been verified recently: it is
/// blocked before the first successful check, from the first mismatch, once the last success is too old, and on a bad
/// configuration. With the proxy disabled, behaviour is the .NET default, as before. Public scrip-master downloads do
/// not go through here. Each process holds its own instance and verifies for itself.
/// </summary>
public sealed class FlatTradeConnectivity
{
    static readonly TimeSpan IstOffset = TimeSpan.FromHours(5.5);
    static readonly TimeOnly SessionOpen = new(9, 15);
    static readonly TimeOnly SessionClose = new(15, 30);
    static readonly TimeSpan ProxyProbeTimeout = TimeSpan.FromSeconds(5);

    readonly FlatTradeProxyOptions _options;
    readonly bool _replay;
    readonly IReadOnlyList<string> _violations;
    readonly ILogger _logger;
    readonly TimeProvider _time;
    readonly IWebProxy? _proxy;

    readonly Lock _sync = new();
    readonly SemaphoreSlim _checking = new(1, 1);
    Task? _firstCheck;
    CancellationTokenSource _mismatch = new();
    int _mismatches; // consecutive sightings of a wrong address; only a matching one resets it
    bool _proxyDown;
    bool _checkUnavailable;
    string _detail = "";
    IPAddress? _observed;
    DateTimeOffset? _lastCheck;
    DateTimeOffset? _lastVerified;
    long _verifiedTimestamp;
    int _failedChecks;
    DateTimeOffset? _authFailure;
    DateTimeOffset? _brokerFailure;
    DateTimeOffset? _feedExpectedSince;
    long _lastMarketDataTicks;

    public FlatTradeConnectivity(
        FlatTradeProxyOptions options, bool replay = false, ILogger<FlatTradeConnectivity>? logger = null, TimeProvider? time = null)
    {
        _options = options;
        _replay = replay;
        _violations = options.Violations();
        _logger = logger ?? (ILogger)NullLogger.Instance;
        _time = time ?? TimeProvider.System;

        if (options.Enabled && _violations.Count == 0)
        {
            // DEFERRED (audit finding F82) -- with the default "http" scheme the proxy username/password travel with
            // Basic authentication, unencrypted between this machine and the proxy. Broker traffic stays TLS end to
            // end inside the CONNECT tunnel. Scheme "https" is supported by this runtime, but the provider documents
            // no such endpoint.
            _proxy = new FixedProxy(
                new UriBuilder(options.Scheme, options.Host, options.Port).Uri,
                new NetworkCredential(options.Username, options.Password));
        }
    }

    public bool ProxyEnabled => _options.Enabled;

    public bool ReplayBlocked => _replay;

    public FlatTradeProxyOptions Options => _options;

    /// <summary>Cancelled while a confirmed (twice seen) egress mismatch is in force, so an open feed can be closed.</summary>
    public CancellationToken MismatchToken
    {
        get { lock (_sync) return _mismatch.Token; }
    }

    /// <summary>The primary handler for broker REST calls.</summary>
    public HttpMessageHandler CreateHttpHandler()
    {
        if (!_replay && !_options.Enabled) return new SocketsHttpHandler();
        if (_replay || _proxy is null) return new RefusingHandler(this);
        return new GateHandler(this, CreateProxiedHandler());
    }

    /// <summary>Call before every WebSocket connect, including each reconnect.</summary>
    public async Task ConfigureWebSocketAsync(ClientWebSocket socket, CancellationToken ct)
    {
        await EnsureUsableAsync(ct);
        if (_options.Enabled) socket.Options.Proxy = _proxy;
    }

    /// <summary>Connects a configured socket, bounding the proxied handshake and classifying its failure.</summary>
    public async Task ConnectAsync(ClientWebSocket socket, Uri uri, CancellationToken ct)
    {
        await ConfigureWebSocketAsync(socket, ct);
        if (!_options.Enabled)
        {
            await socket.ConnectAsync(uri, ct);
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.ConnectTimeoutSeconds));
        try
        {
            await socket.ConnectAsync(uri, timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await ReportRequestFailureAsync(ex, ct);
            throw new FlatTradeConnectivityException(
                timeout.IsCancellationRequested
                    ? "The FlatTrade WebSocket handshake through the proxy timed out."
                    : $"The FlatTrade WebSocket handshake through the proxy failed: {ex.Message}",
                inner: ex);
        }

        // The verification may have been lost while the handshake was in flight: nothing is sent on such a socket.
        if (BlockReason() is { } reason)
        {
            socket.Abort();
            throw new FlatTradeConnectivityException(reason);
        }

        ReportBrokerSuccess();
    }

    /// <summary>
    /// Throws when a broker call must not be made. The first caller waits for the first egress check; later recovery
    /// is driven by <see cref="FlatTradeConnectivityMonitor"/>.
    /// </summary>
    public async Task EnsureUsableAsync(CancellationToken ct)
    {
        if (_replay) throw new FlatTradeConnectivityException("Broker requests are blocked in replay mode.", isPermanent: true);
        if (!_options.Enabled) return;
        if (_violations.Count > 0)
        {
            throw new FlatTradeConnectivityException(
                "FlatTrade proxy is enabled but not usable, so the broker call was not made: " + string.Join("; ", _violations) + ".",
                isPermanent: true);
        }

        Task? first = null;
        lock (_sync)
        {
            if (_lastCheck is null) first = _firstCheck ??= VerifyEgressAsync(CancellationToken.None);
        }
        if (first is not null) await first.WaitAsync(ct);

        if (BlockReason() is { } reason) throw new FlatTradeConnectivityException(reason);
    }

    /// <summary>Why a new broker call may not be made right now; null when it may.</summary>
    string? BlockReason()
    {
        if (!_options.Enabled && !_replay) return null;
        var s = Snapshot();
        return s.BrokerBlocked
            ? $"The broker call was not made: FlatTrade proxy egress is not verified ({s.State}: {s.Detail})."
            : null;
    }

    /// <summary>
    /// Fetches the egress address through the proxy and returns whether the expected one was verified. A wrong address
    /// blocks new broker traffic at once; a second sighting confirms it. Only a matching answer clears it -- never the
    /// check service failing to answer.
    /// </summary>
    public async Task<bool> VerifyEgressAsync(CancellationToken ct)
    {
        if (_replay || !_options.Enabled || _violations.Count > 0) return false;

        await _checking.WaitAsync(ct);
        try
        {
            var expected = IPAddress.Parse(_options.ExpectedEgressIp);
            var first = await ObserveEgressAsync(ct);
            // Recorded before the confirming check, so nothing new is sent while that check runs.
            Apply(first, expected);
            if (first.Address is not null && !first.Address.Equals(expected))
                Apply(await ObserveEgressAsync(ct), expected);

            bool verified;
            lock (_sync)
            {
                verified = _mismatches == 0 && !_proxyDown && !_checkUnavailable && _lastVerified is not null;
                _failedChecks = verified ? 0 : _failedChecks + 1;
            }

            LogCheck();
            return verified;
        }
        finally
        {
            _checking.Release();
        }
    }

    void Apply((IPAddress? Address, bool ProxyFailure, string Detail) result, IPAddress expected)
    {
        CancellationTokenSource? toCancel = null;
        lock (_sync)
        {
            _lastCheck = _time.GetUtcNow();
            if (result.Address is { } address)
            {
                _observed = address;
                _proxyDown = false;
                _checkUnavailable = false;
                if (address.Equals(expected))
                {
                    if (_mismatches >= 2) _mismatch = new CancellationTokenSource();
                    _mismatches = 0;
                    _lastVerified = _lastCheck;
                    _verifiedTimestamp = _time.GetTimestamp();
                    _detail = "egress matches the expected static IP";
                }
                else
                {
                    if (++_mismatches == 2) toCancel = _mismatch;
                    _detail = "egress address differs from the expected static IP";
                }
            }
            else
            {
                _proxyDown = result.ProxyFailure;
                _checkUnavailable = !result.ProxyFailure;
                _detail = result.Detail;
            }
        }

        toCancel?.Cancel();
    }

    public void ReportBrokerAuthenticationFailure(string sanitizedReason)
    {
        lock (_sync) _authFailure = _time.GetUtcNow();
        _logger.LogWarning("FlatTrade broker authentication failure: {Reason}", sanitizedReason);
    }

    public void ReportBrokerAuthenticationSuccess()
    {
        lock (_sync) _authFailure = null;
    }

    public void ReportBrokerSuccess()
    {
        lock (_sync)
        {
            _proxyDown = false;
            _brokerFailure = null;
        }
    }

    /// <summary>The proxy carried the call, but the broker answered with a server error.</summary>
    public void ReportBrokerServerError(int status)
    {
        lock (_sync)
        {
            _proxyDown = false;
            _brokerFailure = _time.GetUtcNow();
        }
        _logger.LogWarning("FlatTrade broker failure: HTTP {Status}", status);
    }

    /// <summary>
    /// A broker request failed. A proxy that cannot be reached, or rejects the credential, is a proxy failure;
    /// otherwise it is recorded as a broker failure.
    /// </summary>
    public async Task ReportRequestFailureAsync(Exception ex, CancellationToken ct)
    {
        if (_proxy is null) return;
        var rejected = IsProxyAuthenticationRejection(ex);
        if (!rejected && await CanReachProxyAsync(ct))
        {
            lock (_sync) _brokerFailure = _time.GetUtcNow();
            _logger.LogWarning("FlatTrade broker failure: {Type} while the proxy accepts connections", ex.GetType().Name);
            return;
        }

        lock (_sync)
        {
            _proxyDown = true;
            _detail = rejected ? "the proxy rejected the configured credential" : "the proxy cannot be reached";
        }
        _logger.LogError("FlatTrade proxy transport failure: {Detail}. No direct connection is attempted.",
            rejected ? "credential rejected" : "unreachable");
    }

    /// <summary>Set while a live feed is meant to be running, so silence during an outage counts as stale too.</summary>
    public void ReportFeedExpected(bool expected)
    {
        lock (_sync) _feedExpectedSince = expected ? _time.GetUtcNow() : null;
    }

    public void ReportMarketData() => Volatile.Write(ref _lastMarketDataTicks, _time.GetUtcNow().UtcTicks);

    public FlatTradeConnectivitySnapshot Snapshot()
    {
        var now = _time.GetUtcNow();
        var ticks = Volatile.Read(ref _lastMarketDataTicks);
        DateTimeOffset? lastData = ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);

        lock (_sync)
        {
            // Age by wall clock or monotonic clock, whichever is older, so a clock set backwards cannot extend it.
            TimeSpan? age = null;
            if (_lastVerified is { } verifiedAt)
            {
                var wall = now - verifiedAt;
                var elapsed = _time.GetElapsedTime(_verifiedTimestamp);
                age = wall > elapsed ? wall : elapsed;
            }
            var stale = age > TimeSpan.FromSeconds(_options.MaxVerificationAgeSeconds);

            var (state, detail) =
                _replay ? (FlatTradeProxyState.ReplayBlocked, "replay mode: broker and proxy traffic are blocked")
                : !_options.Enabled ? (FlatTradeProxyState.Disabled, "proxy disabled")
                : _violations.Count > 0 ? (FlatTradeProxyState.ConfigurationInvalid, string.Join("; ", _violations))
                : _mismatches > 0 ? (FlatTradeProxyState.EgressMismatch,
                    $"egress address differs from the expected static IP ({(_mismatches > 1 ? "confirmed" : "seen once")})")
                : _proxyDown ? (FlatTradeProxyState.ProxyTransportFailure, _detail)
                : stale ? (FlatTradeProxyState.VerificationStale,
                    "the last successful egress check is too old" + (_checkUnavailable ? "; " + _detail : ""))
                : _checkUnavailable ? (FlatTradeProxyState.EgressCheckUnavailable, _detail)
                : _lastVerified is not null ? (FlatTradeProxyState.Verified, _detail)
                : (FlatTradeProxyState.NotVerified, "egress not verified yet");

            // A recently verified process keeps going through a check-service or proxy hiccup (still only via the proxy).
            var blocked = _replay
                || (_options.Enabled && (_violations.Count > 0 || _mismatches > 0 || _lastVerified is null || stale));

            return new FlatTradeConnectivitySnapshot(
                state, detail,
                _options.Enabled ? _options.ExpectedEgressIp : null, _observed?.ToString(),
                _lastCheck, _lastVerified, _authFailure,
                IsStale(now, lastData, _feedExpectedSince), lastData, now)
            {
                BrokerBlocked = blocked,
                MismatchConfirmed = _mismatches > 1,
                FailedChecks = _failedChecks,
                BrokerFailureUtc = _brokerFailure,
                ProxyEndpoint = _options.Enabled ? $"{_options.Scheme}://{_options.Host}:{_options.Port}" : null,
            };
        }
    }

    bool IsStale(DateTimeOffset now, DateTimeOffset? lastData, DateTimeOffset? expectedSince)
    {
        if (expectedSince is not { } since) return false;
        var ist = now.ToOffset(IstOffset);
        if (ist.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) return false;
        var time = TimeOnly.FromDateTime(ist.DateTime);
        if (time < SessionOpen || time >= SessionClose) return false;

        var open = new DateTimeOffset(ist.Date + SessionOpen.ToTimeSpan(), IstOffset);
        var reference = lastData is { } data && data > since ? data : since;
        if (open > reference) reference = open;
        return now - reference > TimeSpan.FromSeconds(_options.MarketDataStaleAfterSeconds);
    }

    SocketsHttpHandler CreateProxiedHandler() => new()
    {
        UseProxy = true,
        Proxy = _proxy,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(_options.ConnectTimeoutSeconds),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    };

    async Task<(IPAddress? Address, bool ProxyFailure, string Detail)> ObserveEgressAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.EgressCheckTimeoutSeconds));
        try
        {
            // A fresh connection every time, so the check never reports what an old tunnel looked like.
            using var client = new HttpClient(CreateProxiedHandler());
            using var response = await client.GetAsync(_options.EgressCheckUrl, timeout.Token);
            if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
                return (null, true, "the proxy rejected the configured credential");
            if (!response.IsSuccessStatusCode)
                return (null, false, $"the IP-check service answered HTTP {(int)response.StatusCode}");

            var body = (await response.Content.ReadAsStringAsync(timeout.Token)).Trim();
            return IPAddress.TryParse(body, out var address)
                ? (address, false, "")
                : (null, false, "the IP-check service did not answer with an IP address");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            if (IsProxyAuthenticationRejection(ex)) return (null, true, "the proxy rejected the configured credential");
            if (!await CanReachProxyAsync(ct)) return (null, true, "the proxy cannot be reached");
            return (null, false, $"the IP check failed ({ex.GetType().Name}) although the proxy accepts connections");
        }
    }

    async Task<bool> CanReachProxyAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProxyProbeTimeout);
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(_options.Host, _options.Port, timeout.Token);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    static bool IsProxyAuthenticationRejection(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired }) return true;
            if (ex is HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } && ex.Message.Contains("407", StringComparison.Ordinal)) return true;
        }
        return false;
    }

    void LogCheck()
    {
        var s = Snapshot();
        var level = s.State switch
        {
            FlatTradeProxyState.Verified => LogLevel.Information,
            FlatTradeProxyState.EgressCheckUnavailable => LogLevel.Warning,
            _ => LogLevel.Error,
        };
        _logger.Log(level, "FlatTrade proxy egress check: {State} -- {Detail} (expected {Expected}, observed {Observed}, broker blocked {Blocked}, failed checks {Failed})",
            s.State, s.Detail, s.ExpectedEgressIp, s.ObservedEgressIp, s.BrokerBlocked, s.FailedChecks);
    }

    /// <summary>Always the configured proxy: no bypass list, no loopback exception, no environment override.</summary>
    sealed class FixedProxy(Uri address, ICredentials credentials) : IWebProxy
    {
        public ICredentials? Credentials { get; set; } = credentials;

        public Uri GetProxy(Uri destination) => address;

        public bool IsBypassed(Uri host) => false;
    }

    sealed class GateHandler(FlatTradeConnectivity owner, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await owner.EnsureUsableAsync(cancellationToken);
            try
            {
                var response = await base.SendAsync(request, cancellationToken);
                if (response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired)
                {
                    response.Dispose();
                    var rejection = new HttpRequestException("The proxy rejected the configured credential.", null, HttpStatusCode.ProxyAuthenticationRequired);
                    throw rejection;
                }
                if ((int)response.StatusCode >= 500) owner.ReportBrokerServerError((int)response.StatusCode);
                else owner.ReportBrokerSuccess();
                return response;
            }
            catch (HttpRequestException ex)
            {
                await owner.ReportRequestFailureAsync(ex, cancellationToken);
                throw;
            }
        }
    }

    sealed class RefusingHandler(FlatTradeConnectivity owner) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await owner.EnsureUsableAsync(cancellationToken);
            throw new FlatTradeConnectivityException("The broker call was not made: the proxy is not usable.", isPermanent: true);
        }
    }
}
