namespace NiftySignal.Domain;

/// <summary>
/// State of the configured FlatTrade egress proxy, as one process sees it. Broker authentication failure and
/// market-data staleness are reported separately on <see cref="FlatTradeConnectivitySnapshot"/>: they are different
/// faults and can be true while the proxy itself is healthy.
/// </summary>
public enum FlatTradeProxyState
{
    Disabled,
    /// <summary>Historical replay: no broker or proxy traffic is allowed at all.</summary>
    ReplayBlocked,
    ConfigurationInvalid,
    NotVerified,
    Verified,
    /// <summary>The external IP-check service could not answer. Says nothing about the broker connection.</summary>
    EgressCheckUnavailable,
    /// <summary>
    /// A check saw an address other than the expected one. New broker traffic is blocked from the first sighting; an
    /// open feed is closed only once <see cref="FlatTradeConnectivitySnapshot.MismatchConfirmed"/>.
    /// </summary>
    EgressMismatch,
    ProxyTransportFailure,
    /// <summary>The last successful check is older than the configured maximum age. New broker traffic is blocked.</summary>
    VerificationStale,
}

/// <summary>Carries no credential, token or request code: it is logged, pushed over SignalR and shown on the Dashboard.</summary>
public sealed record FlatTradeConnectivitySnapshot(
    FlatTradeProxyState State,
    string Detail,
    string? ExpectedEgressIp,
    string? ObservedEgressIp,
    DateTimeOffset? LastCheckUtc,
    DateTimeOffset? LastVerifiedUtc,
    DateTimeOffset? BrokerAuthFailureUtc,
    bool MarketDataStale,
    DateTimeOffset? LastMarketDataUtc,
    DateTimeOffset ReportedUtc)
{
    /// <summary>True when this process will not open a new broker connection or send a new broker request.</summary>
    public bool BrokerBlocked { get; init; }

    public bool MismatchConfirmed { get; init; }

    /// <summary>Egress checks in a row that did not verify the expected address; 0 after a success.</summary>
    public int FailedChecks { get; init; }

    /// <summary>The proxy was reachable but a broker request or handshake failed, or the broker answered with a server error.</summary>
    public DateTimeOffset? BrokerFailureUtc { get; init; }

    /// <summary>"scheme://host:port" of the configured proxy, so two processes' settings can be compared. No credential.</summary>
    public string? ProxyEndpoint { get; init; }
}
