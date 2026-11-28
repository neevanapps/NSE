using NiftySignal.Domain;

namespace NiftySignal.Dashboard.Services;

/// <summary>The Host's last pushed connectivity snapshot, in memory only.</summary>
public sealed class FlatTradeConnectivityStore
{
    FlatTradeConnectivitySnapshot? _host;

    public FlatTradeConnectivitySnapshot? Host => Volatile.Read(ref _host);

    public void ApplyHost(FlatTradeConnectivitySnapshot snapshot) =>
        Volatile.Write(ref _host, snapshot with { Detail = snapshot.Detail.Length > 300 ? snapshot.Detail[..300] : snapshot.Detail });

    /// <summary>
    /// What differs between the Dashboard's and the Host's proxy settings; null when they agree. Passwords are never
    /// compared or carried: a wrong one shows as that process's own proxy failure.
    /// </summary>
    public static string? SettingsDifference(FlatTradeConnectivitySnapshot dashboard, FlatTradeConnectivitySnapshot host)
    {
        if (dashboard.State == FlatTradeProxyState.ReplayBlocked || host.State == FlatTradeProxyState.ReplayBlocked) return null;
        if ((dashboard.State == FlatTradeProxyState.Disabled) != (host.State == FlatTradeProxyState.Disabled))
            return "proxy is enabled in only one of Host and Dashboard";
        if (!string.Equals(dashboard.ProxyEndpoint, host.ProxyEndpoint, StringComparison.OrdinalIgnoreCase))
            return "Host and Dashboard use different proxy endpoints";
        return string.Equals(dashboard.ExpectedEgressIp, host.ExpectedEgressIp, StringComparison.OrdinalIgnoreCase)
            ? null
            : "Host and Dashboard expect different egress addresses";
    }
}
