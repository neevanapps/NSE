using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using NiftySignal.Ingestion.FlatTrade.Connectivity;

namespace NiftySignal.Tests.Ingestion;

/// <summary>
/// Records what this runtime does with an https:// proxy address: whether it opens TLS to the proxy itself. It says
/// nothing about whether any provider offers such an endpoint.
/// </summary>
public class FlatTradeHttpsProxySupportTests
{
    const byte TlsHandshakeRecord = 0x16;

    [Fact]
    public async Task HttpClient_OpensTlsToAnHttpsProxy() =>
        Assert.Equal(TlsHandshakeRecord, await FirstByteSentToProxyAsync(async (proxy, ct) =>
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = true, Proxy = proxy });
            await client.GetAsync("https://broker.invalid/", ct);
        }));

    [Fact]
    public async Task ClientWebSocket_OpensTlsToAnHttpsProxy() =>
        Assert.Equal(TlsHandshakeRecord, await FirstByteSentToProxyAsync(async (proxy, ct) =>
        {
            using var socket = new ClientWebSocket();
            socket.Options.Proxy = proxy;
            await socket.ConnectAsync(new Uri("wss://broker.invalid/feed"), ct);
        }));

    [Theory]
    [InlineData("http", (int)'G')] // plain "GET"
    [InlineData("https", TlsHandshakeRecord)]
    public async Task TheConfiguredScheme_DecidesHowTheProxyIsContacted(string scheme, int expectedFirstByte) =>
        Assert.Equal(expectedFirstByte, await FirstByteAtAsync(async (port, ct) =>
        {
            var settings = Settings(port, scheme);
            await new FlatTradeConnectivity(settings).VerifyEgressAsync(ct);
        }));

    [Theory]
    [InlineData("socks5")]
    [InlineData("HTTPS ")]
    [InlineData("")]
    public void AnUnknownScheme_IsAConfigurationError(string scheme) =>
        Assert.Contains(Settings(1000, scheme).Violations(), v => v.Contains("Scheme", StringComparison.Ordinal));

    static FlatTradeProxyOptions Settings(int port, string scheme) => new()
    {
        Enabled = true,
        Scheme = scheme,
        Host = "127.0.0.1",
        Port = port,
        Username = "u",
        Password = "p",
        ExpectedEgressIp = "2001:db8::1",
        EgressCheckUrl = "http://ipcheck.invalid/ip",
        EgressCheckTimeoutSeconds = 3,
    };

    static Task<int> FirstByteSentToProxyAsync(Func<IWebProxy, CancellationToken, Task> call) =>
        FirstByteAtAsync((port, ct) => call(new WebProxy($"https://127.0.0.1:{port}"), ct));

    static async Task<int> FirstByteAtAsync(Func<int, CancellationToken, Task> call)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var received = Task.Run(async () =>
        {
            using var accepted = await listener.AcceptTcpClientAsync(timeout.Token);
            var one = new byte[1];
            return await accepted.GetStream().ReadAsync(one, timeout.Token) == 1 ? one[0] : -1;
        });

        var request = call(port, timeout.Token);
        var finished = await Task.WhenAny(received, request);
        if (finished == request && request.IsFaulted && !received.IsCompleted)
        {
            await Task.WhenAny(received, Task.Delay(500));
            if (!received.IsCompleted) await request; // surfaces "scheme not supported" instead of a timeout
        }

        var first = await received;
        try { await request; } catch (Exception) { /* the fake proxy hangs up */ }
        return first;
    }
}
