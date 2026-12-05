using Microsoft.Extensions.Configuration;
using NiftySignal.Dashboard.Services;
using Xunit;

namespace NiftySignal.Tests.Reliability;

public sealed class HttpsEndpointTests
{
    static IConfiguration Cfg(params (string, string)[] kv) => new ConfigurationBuilder().AddInMemoryCollection(kv.Select(x => new KeyValuePair<string, string?>(x.Item1, x.Item2))).Build();

    [Fact] public void PlainHttpLocalhost_HasNoHttpsEndpoint() => Assert.False(HttpsEndpoint.IsConfigured(Cfg(("Urls", "http://localhost:5210"))));
    [Fact] public void NothingConfigured_HasNoHttpsEndpoint() => Assert.False(HttpsEndpoint.IsConfigured(Cfg()));
    [Fact] public void AnHttpsUrl_KeepsTheRedirect() => Assert.True(HttpsEndpoint.IsConfigured(Cfg(("Urls", "http://localhost:5210;https://localhost:5211"))));
    [Fact] public void AnExplicitHttpsPort_KeepsTheRedirect() => Assert.True(HttpsEndpoint.IsConfigured(Cfg(("HTTPS_PORT", "443"))));
    [Fact] public void AKestrelHttpsEndpoint_KeepsTheRedirect() => Assert.True(HttpsEndpoint.IsConfigured(Cfg(("Kestrel:Endpoints:Web:Url", "https://*:443"))));
}
