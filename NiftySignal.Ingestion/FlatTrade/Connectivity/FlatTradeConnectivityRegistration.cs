using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace NiftySignal.Ingestion.FlatTrade.Connectivity;

public static class FlatTradeConnectivityRegistration
{
    /// <summary>
    /// Registers the broker REST client on the shared transport, plus the egress monitor. Needs
    /// <see cref="FlatTradeOptions"/> configured. The public scrip-master clients are registered elsewhere and stay direct.
    /// </summary>
    public static IServiceCollection AddFlatTradeBrokerClient(this IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var configuration = sp.GetRequiredService<IConfiguration>();
            var proxy = sp.GetRequiredService<IOptions<FlatTradeOptions>>().Value.Proxy
                .WithPassword(configuration[FlatTradeProxyOptions.PasswordVariable]);
            var replay = string.Equals(configuration["Replay:Enabled"], "true", StringComparison.OrdinalIgnoreCase);
            return new FlatTradeConnectivity(proxy, replay, sp.GetService<ILogger<FlatTradeConnectivity>>());
        });
        services.AddHttpClient<FlatTradeAuthClient>()
            .ConfigurePrimaryHttpMessageHandler(sp => sp.GetRequiredService<FlatTradeConnectivity>().CreateHttpHandler());
        services.AddHostedService<FlatTradeConnectivityMonitor>();
        return services;
    }
}
