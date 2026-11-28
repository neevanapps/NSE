using NiftySignal.Domain;
using NiftySignal.Ingestion.FlatTrade.Connectivity;
using NiftySignal.Notifications;

namespace NiftySignal.Host;

/// <summary>
/// Forwards the Host's connectivity snapshot to the Dashboard over the existing push channel and sends one Telegram
/// message when the connectivity condition changes. A failing IP-check service is logged only, not alerted.
/// </summary>
public sealed class FlatTradeConnectivityHostSink(DashboardPushClient dashboard, ITelegramNotifier telegram) : IFlatTradeConnectivitySink
{
    string _alerted = "";

    public async Task PublishAsync(FlatTradeConnectivitySnapshot snapshot, CancellationToken ct)
    {
        await dashboard.PushFlatTradeConnectivityAsync(snapshot, ct);

        var condition = Describe(snapshot);
        if (condition == _alerted) return;
        var message = condition.Length == 0
            ? "NiftySignal: FlatTrade connectivity has recovered."
            : $"NiftySignal: FlatTrade connectivity problem -- {condition}. No direct connection is used.";
        _alerted = condition;
        await telegram.SendAsync(NotificationCategory.ConnectionFailure, message, ct);
    }

    /// <summary>Empty when there is nothing to alert about.</summary>
    internal static string Describe(FlatTradeConnectivitySnapshot s)
    {
        var parts = new List<string>();
        if (s.State is FlatTradeProxyState.ConfigurationInvalid) parts.Add("proxy configuration is invalid, broker calls blocked");
        if (s.State is FlatTradeProxyState.EgressMismatch)
            parts.Add(s.MismatchConfirmed ? "egress IP mismatch confirmed, broker calls blocked and feed closed" : "egress IP mismatch, broker calls blocked");
        if (s.State is FlatTradeProxyState.ProxyTransportFailure)
            parts.Add(s.BrokerBlocked ? "proxy transport failure, broker calls blocked" : "proxy transport failure");
        if (s.State is FlatTradeProxyState.VerificationStale) parts.Add("egress verification is stale, new broker connections blocked");
        // Only when it actually blocks: a failed check on a recently verified process is logged, not alerted.
        if (s.State is FlatTradeProxyState.EgressCheckUnavailable && s.BrokerBlocked)
            parts.Add("egress not yet verified (IP-check service unavailable), broker calls blocked");
        if (s.BrokerAuthFailureUtc is not null) parts.Add("broker authentication failure");
        if (s.MarketDataStale) parts.Add("market data is stale");
        return string.Join("; ", parts);
    }
}
