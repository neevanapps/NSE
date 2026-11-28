using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NiftySignal.Domain.Abstractions;

namespace NiftySignal.Tests.Ingestion;

/// <summary>
/// A loopback HTTP proxy for tests. It never forwards anything: it answers for the destination itself, so a request
/// that reaches it demonstrably travelled through the proxy. Broker host names used with it do not resolve.
/// </summary>
sealed class FakeProxy : IAsyncDisposable
{
    public const string User = "proxy-user";
    public const string Password = "proxy-secret-9f3c";

    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    readonly CancellationTokenSource _stop = new();

    public FakeProxy()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public int Port { get; }

    /// <summary>Authorized request lines, in arrival order.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    public volatile string EgressAnswer = "2001:db8::513";
    public volatile int EgressStatus = 200;
    /// <summary>When set, supplies each successive egress answer.</summary>
    public ConcurrentQueue<string> EgressSequence { get; } = new();
    public bool RejectCredentials { get; set; }
    public bool Hang { get; set; }
    public bool UntrustedTls { get; set; }
    public bool CloseFeedAfterTick { get; set; }
    public string BrokerBody { get; set; } = """{"stat":"Ok","lp":"100.5","c":"99.0","token":"session-token","client":"CLIENT"}""";
    public int BrokerStatus { get; set; } = 200;
    public volatile bool TlsHandshakeCompleted;
    /// <summary>Awaited before an egress check is answered, with that check's 1-based number, so a test can hold it.</summary>
    public Func<int, Task>? BeforeEgressAnswer { get; set; }
    /// <summary>Awaited before a WebSocket upgrade is accepted.</summary>
    public Func<Task>? BeforeFeedUpgrade { get; set; }
    /// <summary>Each release sends one more tick (price 101.5) on an open, authenticated feed.</summary>
    public SemaphoreSlim PushTick { get; } = new(0);
    int _checks;

    public IEnumerable<string> BrokerRequests => Requests.Where(r => !r.Contains("ipcheck", StringComparison.Ordinal));

    async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = ServeAsync(client);
            }
        }
        catch (Exception) when (_stop.IsCancellationRequested)
        {
        }
    }

    async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            while (await ReadHeadAsync(stream) is { } head)
            {
                if (Hang) { await Task.Delay(Timeout.Infinite, _stop.Token); }

                var length = Header(head, "Content-Length") is { } l ? int.Parse(l) : 0;
                if (length > 0) await stream.ReadExactlyAsync(new byte[length], _stop.Token);

                var expected = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes($"{User}:{Password}"));
                if (RejectCredentials || Header(head, "Proxy-Authorization") != expected)
                {
                    await WriteAsync(stream, "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\n\r\n");
                    continue;
                }

                var line = head[..head.IndexOf("\r\n", StringComparison.Ordinal)];
                Requests.Enqueue(line);

                if (line.StartsWith("CONNECT ", StringComparison.Ordinal))
                {
                    await WriteAsync(stream, "HTTP/1.1 200 Connection Established\r\n\r\n");
                    if (UntrustedTls) { await ServeUntrustedTlsAsync(stream); return; }
                    if (await ReadHeadAsync(stream) is { } inner) await ServeFeedAsync(stream, inner);
                    return;
                }

                if (Header(head, "Upgrade") is not null) { await ServeFeedAsync(stream, head); return; }

                var isCheck = line.Contains("ipcheck", StringComparison.Ordinal);
                if (isCheck && BeforeEgressAnswer is { } hold) await hold(Interlocked.Increment(ref _checks));
                var status = isCheck ? EgressStatus : BrokerStatus;
                var body = !isCheck ? BrokerBody : EgressSequence.TryDequeue(out var next) ? next : EgressAnswer;
                await WriteAsync(stream, $"HTTP/1.1 {status} X\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}");
            }
        }
        catch (Exception)
        {
            // A client that drops its connection is normal in these tests.
        }
    }

    async Task ServeFeedAsync(Stream stream, string head)
    {
        var key = Header(head, "Sec-WebSocket-Key")!;
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        if (BeforeFeedUpgrade is { } hold) await hold();
        await WriteAsync(stream, $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n");
        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
        var buffer = new byte[4096];
        while (socket.State == WebSocketState.Open)
        {
            var received = await socket.ReceiveAsync(buffer, _stop.Token);
            if (received.MessageType == WebSocketMessageType.Close) return;
            if (!Encoding.UTF8.GetString(buffer, 0, received.Count).Contains("\"t\":\"a\"", StringComparison.Ordinal)) continue;

            foreach (var message in new[] { """{"t":"ak","s":"OK"}""", """{"t":"tk","e":"NSE","tk":"26000","lp":"100.5"}""" })
                await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, _stop.Token);
            if (CloseFeedAfterTick)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "test", _stop.Token);
                await Task.Delay(500, _stop.Token);
                return;
            }
            _ = PushTicksAsync(socket);
        }
    }

    async Task PushTicksAsync(WebSocket socket)
    {
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                await PushTick.WaitAsync(_stop.Token);
                await socket.SendAsync(Encoding.UTF8.GetBytes("""{"t":"tf","e":"NSE","tk":"26000","lp":"101.5"}"""), WebSocketMessageType.Text, true, _stop.Token);
            }
        }
        catch (Exception)
        {
            // The socket closing under the pusher is normal.
        }
    }

    async Task ServeUntrustedTlsAsync(Stream stream)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=broker.invalid", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
        await using var tls = new SslStream(stream, leaveInnerStreamOpen: true);
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, _stop.Token);
        // The server side can finish first; only application data proves the client accepted the certificate.
        if (await ReadHeadAsync(tls) is not null) TlsHandshakeCompleted = true;
    }

    async Task<string?> ReadHeadAsync(Stream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one, _stop.Token) == 1)
        {
            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^1] == '\n' && bytes[^2] == '\r' && bytes[^3] == '\n' && bytes[^4] == '\r')
                return Encoding.ASCII.GetString([.. bytes]);
        }
        return null;
    }

    static string? Header(string head, string name) => head.Split("\r\n")
        .Where(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
        .Select(l => l[(name.Length + 1)..].Trim())
        .FirstOrDefault();

    async Task WriteAsync(Stream stream, string text) => await stream.WriteAsync(Encoding.UTF8.GetBytes(text), _stop.Token);

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        return ValueTask.CompletedTask;
    }
}

/// <summary>A reachable "broker" on loopback that counts connections: with the proxy on, it must never get one.</summary>
sealed class DirectTrap : IDisposable
{
    readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    int _connections;

    public DirectTrap()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public int Port { get; }

    public int Connections => Volatile.Read(ref _connections);

    async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                using var client = await _listener.AcceptTcpClientAsync();
                Interlocked.Increment(ref _connections);
            }
        }
        catch (Exception)
        {
        }
    }

    public void Dispose() => _listener.Stop();
}

sealed class FakeGapRecorder : IDataGapRecorder
{
    public ConcurrentQueue<string> Reasons { get; } = new();

    public Task<long> RecordGapStartedAsync(DateTimeOffset startedAt, string reason, CancellationToken cancellationToken)
    {
        Reasons.Enqueue(reason);
        return Task.FromResult(1L);
    }

    public Task RecordGapAttemptAsync(long gapId, string reason, CancellationToken cancellationToken)
    {
        Reasons.Enqueue(reason);
        return Task.CompletedTask;
    }

    public Task RecordGapEndedAsync(long gapId, DateTimeOffset endedAt, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task CloseAllOpenGapsAsync(DateTimeOffset endedAt, CancellationToken cancellationToken) => Task.CompletedTask;
}
