using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NiftySignal.Domain;

namespace NiftySignal.Ingestion.FlatTrade.Connectivity;

/// <summary>Receives a periodic snapshot; the application decides whether to alert or forward it.</summary>
public interface IFlatTradeConnectivitySink
{
    Task PublishAsync(FlatTradeConnectivitySnapshot snapshot, CancellationToken ct);
}

/// <summary>
/// Checks the egress at startup and then on the configured interval, and publishes a snapshot every few seconds. A
/// failed check is retried after a short, growing delay for a bounded number of attempts; after that the configured
/// interval applies again. Does nothing at all when the proxy is disabled or in replay mode, so a replay never contacts
/// the proxy.
/// </summary>
public sealed class FlatTradeConnectivityMonitor(
    FlatTradeConnectivity connectivity,
    IEnumerable<IFlatTradeConnectivitySink> sinks,
    ILogger<FlatTradeConnectivityMonitor> logger) : BackgroundService
{
    static readonly TimeSpan PublishInterval = TimeSpan.FromSeconds(15);

    public static readonly IReadOnlyList<TimeSpan> DefaultRetryDelays =
        [.. new[] { 5, 10, 20, 40, 60 }.Select(s => TimeSpan.FromSeconds(s))];

    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = DefaultRetryDelays;

    /// <summary>How long to wait before the next check, given how many in a row have failed.</summary>
    public TimeSpan NextCheckAfter(int failedInARow, TimeSpan interval) =>
        failedInARow >= 1 && failedInARow <= RetryDelays.Count && RetryDelays[failedInARow - 1] < interval
            ? RetryDelays[failedInARow - 1]
            : interval;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!connectivity.ProxyEnabled || connectivity.ReplayBlocked) return;

        var violations = connectivity.Options.Violations();
        if (violations.Count > 0)
        {
            logger.LogCritical("FlatTrade proxy configuration is invalid; every broker call is blocked until it is fixed: {Violations}",
                string.Join("; ", violations));
        }

        var interval = TimeSpan.FromSeconds(Math.Max(1, connectivity.Options.EgressCheckIntervalSeconds));
        var nextCheck = DateTimeOffset.MinValue;
        var failed = 0;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (violations.Count == 0 && DateTimeOffset.UtcNow >= nextCheck)
                    {
                        // Set first, so a check that throws still waits before the next one.
                        nextCheck = DateTimeOffset.UtcNow + NextCheckAfter(failed + 1, interval);
                        if (await connectivity.VerifyEgressAsync(stoppingToken))
                        {
                            if (failed > 0) logger.LogInformation("FlatTrade egress verification recovered after {Failed} failed check(s)", failed);
                            failed = 0;
                            nextCheck = DateTimeOffset.UtcNow + interval;
                        }
                        else
                        {
                            failed++;
                            var wait = NextCheckAfter(failed, interval);
                            nextCheck = DateTimeOffset.UtcNow + wait;
                            logger.LogWarning("FlatTrade egress verification failed {Failed} time(s) in a row; next check in {Wait}", failed, wait);
                        }
                    }

                    var snapshot = connectivity.Snapshot();
                    foreach (var sink in sinks) await sink.PublishAsync(snapshot, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "FlatTrade connectivity monitoring failed -- continuing");
                }

                var until = violations.Count == 0 ? nextCheck - DateTimeOffset.UtcNow : PublishInterval;
                var pause = until < PublishInterval ? until : PublishInterval;
                await Task.Delay(pause > TimeSpan.FromMilliseconds(10) ? pause : TimeSpan.FromMilliseconds(10), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
