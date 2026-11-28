using System.Net;

namespace NiftySignal.Ingestion.FlatTrade.Connectivity;

/// <summary>
/// Bound from "FlatTrade:Proxy". Disabled by default. The password comes from the FLATTRADE_PROXY_PASSWORD
/// environment variable (which wins) or from appsettings.Local.json; never from a committed file.
/// </summary>
public sealed class FlatTradeProxyOptions
{
    public const string PasswordVariable = "FLATTRADE_PROXY_PASSWORD";

    public bool Enabled { get; set; }

    /// <summary>
    /// How this machine talks to the proxy: "http" (default) or "https" (TLS to the proxy itself, certificate
    /// validated). Use "https" only for an endpoint the provider documents as such.
    /// </summary>
    public string Scheme { get; set; } = "http";

    public string Host { get; set; } = "";

    public int Port { get; set; }

    public string Username { get; set; } = "";

    public string Password { get; set; } = "";

    /// <summary>The static address registered for this account; the proxy's observed egress must equal it.</summary>
    public string ExpectedEgressIp { get; set; } = "";

    /// <summary>Plain-text "what is my IP" endpoint, always fetched through the proxy.</summary>
    public string EgressCheckUrl { get; set; } = "https://ifconfig.co/ip";

    public int EgressCheckIntervalSeconds { get; set; } = 300;

    public int EgressCheckTimeoutSeconds { get; set; } = 15;

    /// <summary>New broker traffic is blocked once the last successful check is older than this.</summary>
    public int MaxVerificationAgeSeconds { get; set; } = 900;

    /// <summary>Provisional starting value, not derived from live data: silence longer than this during 09:15-15:30 IST is reported as stale.</summary>
    public int MarketDataStaleAfterSeconds { get; set; } = 60;

    public int ConnectTimeoutSeconds { get; set; } = 30;

    /// <summary>Every reason an enabled proxy cannot be used. Messages name settings only, never their values.</summary>
    public IReadOnlyList<string> Violations()
    {
        var problems = new List<string>();
        if (!Enabled) return problems;

        if (string.IsNullOrWhiteSpace(Host) || Uri.CheckHostName(Host) == UriHostNameType.Unknown)
            problems.Add("FlatTrade:Proxy:Host must be a host name or IP address (no scheme, port or path)");
        if (Port is < 1 or > 65535) problems.Add("FlatTrade:Proxy:Port must be between 1 and 65535");
        if (string.IsNullOrWhiteSpace(Username)) problems.Add("FlatTrade:Proxy:Username is not set");
        if (string.IsNullOrWhiteSpace(Password)) problems.Add($"the proxy password is not set ({PasswordVariable} or FlatTrade:Proxy:Password)");
        if (!IPAddress.TryParse(ExpectedEgressIp, out _)) problems.Add("FlatTrade:Proxy:ExpectedEgressIp must be an IP address");
        if (!Uri.TryCreate(EgressCheckUrl, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp))
            problems.Add("FlatTrade:Proxy:EgressCheckUrl must be an absolute http or https URL");
        if (EgressCheckIntervalSeconds < 1) problems.Add("FlatTrade:Proxy:EgressCheckIntervalSeconds must be positive");
        if (EgressCheckTimeoutSeconds < 1) problems.Add("FlatTrade:Proxy:EgressCheckTimeoutSeconds must be positive");
        if (Scheme is not ("http" or "https"))
            problems.Add("FlatTrade:Proxy:Scheme must be http or https");
        if (MaxVerificationAgeSeconds <= EgressCheckIntervalSeconds)
            problems.Add("FlatTrade:Proxy:MaxVerificationAgeSeconds must be greater than EgressCheckIntervalSeconds");
        if (MarketDataStaleAfterSeconds < 1) problems.Add("FlatTrade:Proxy:MarketDataStaleAfterSeconds must be positive");
        if (ConnectTimeoutSeconds < 1) problems.Add("FlatTrade:Proxy:ConnectTimeoutSeconds must be positive");
        return problems;
    }

    public FlatTradeProxyOptions WithPassword(string? fromEnvironment)
    {
        var copy = (FlatTradeProxyOptions)MemberwiseClone();
        if (!string.IsNullOrEmpty(fromEnvironment)) copy.Password = fromEnvironment;
        return copy;
    }
}
