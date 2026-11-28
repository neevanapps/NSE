using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NiftySignal.Dashboard.Services;
using NiftySignal.Domain;
using NiftySignal.Ingestion.FlatTrade;
using NiftySignal.Ingestion.FlatTrade.Connectivity;

namespace NiftySignal.Tests.Dashboard;

/// <summary>
/// Replay mode and the shared broker transport together, registered in the order the Dashboard's Program uses. No case here can reach a network:
/// replay refuses at the handler, and an enabled proxy without a password is refused as configuration.
/// </summary>
public class ReplayBrokerBlockingTests
{
    static ServiceProvider Dashboard(bool replay, bool proxyEnabled)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Replay:Enabled"] = replay ? "true" : "false",
            ["FlatTrade:UserId"] = "t",
            ["FlatTrade:ApiKey"] = "t",
            ["FlatTrade:ApiSecret"] = "t",
            ["FlatTrade:TokenExchangeUrl"] = "http://127.0.0.1:1/never",
            ["FlatTrade:Proxy:Enabled"] = proxyEnabled ? "true" : "false",
        }).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.Configure<FlatTradeOptions>(configuration.GetSection(FlatTradeOptions.SectionName));
        services.AddFlatTradeBrokerClient();
        if (replay) services.AddHttpClient<FlatTradeAuthClient>().ConfigurePrimaryHttpMessageHandler(() => new ReplayBlockedHandler());
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replay_BlocksTheBrokerClient_WithOrWithoutTheProxy(bool proxyEnabled)
    {
        await using var provider = Dashboard(replay: true, proxyEnabled);
        var client = provider.GetRequiredService<FlatTradeAuthClient>();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ExchangeRequestCodeForTokenAsync("code", CancellationToken.None));

        Assert.Equal("Broker requests are blocked in replay mode.", error.Message);
        var connectivity = provider.GetRequiredService<FlatTradeConnectivity>();
        Assert.True(connectivity.ReplayBlocked);
        Assert.Equal(FlatTradeProxyState.ReplayBlocked, connectivity.Snapshot().State);
        Assert.True(connectivity.Snapshot().BrokerBlocked);
    }

    [Fact]
    public async Task Live_WithAnUnusableProxy_FailsClosed_WithNoDirectCall()
    {
        await using var provider = Dashboard(replay: false, proxyEnabled: true);
        var client = provider.GetRequiredService<FlatTradeAuthClient>();

        var error = await Assert.ThrowsAsync<FlatTradeConnectivityException>(() => client.ExchangeRequestCodeForTokenAsync("code", CancellationToken.None));

        Assert.True(error.IsPermanent);
        Assert.Equal(FlatTradeProxyState.ConfigurationInvalid, provider.GetRequiredService<FlatTradeConnectivity>().Snapshot().State);
    }
}
