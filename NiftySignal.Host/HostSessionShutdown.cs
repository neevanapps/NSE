using NiftySignal.Domain;
using NiftySignal.Domain.Entities;
using NiftySignal.Notifications;

namespace NiftySignal.Host;

/// <summary>What the Host's writers have finished for the current session. In memory only: a restarted Host has to complete a session itself before it may report one.</summary>
public sealed class HostSessionProgress(bool enabled)
{
    static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
    static readonly TimeSpan WriteLimit = TimeSpan.FromSeconds(30);
    /// <summary>Largest single write of left-over ticks, so a long backlog cannot run into <see cref="WriteLimit"/> as one transaction.</summary>
    internal const int WriteBatch = 1000;

    readonly Lock _sync = new();
    DateOnly? _collected, _finalBars;
    long _stored;
    int _unstored;

    public bool Enabled => enabled;

    public void Stored(int ticks)
    {
        lock (_sync) _stored += ticks;
    }

    public void CollectionCompleted(DateOnly day)
    {
        lock (_sync) _collected = day;
    }

    public bool AwaitsFinalBars(DateOnly day)
    {
        lock (_sync) return _collected == day && _finalBars != day;
    }

    public void FinalBarsWritten(DateOnly day)
    {
        lock (_sync) _finalBars = day;
    }

    /// <summary>
    /// Stores the ticks left over at the market close in order, one batch (one transaction) at a time, retrying until they are committed or the service is stopped.
    /// A committed batch is removed from <paramref name="remaining"/>. True only when nothing is left unstored.
    /// </summary>
    public async Task<bool> StoreRemainingAsync(List<Tick> remaining, Func<List<Tick>, CancellationToken, Task> store, ILogger logger, CancellationToken stopping, TimeSpan? retryDelay = null)
    {
        while (remaining.Count > 0)
        {
            lock (_sync) _unstored = remaining.Count;
            try
            {
                using var limited = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                limited.CancelAfter(WriteLimit);
                var count = Math.Min(WriteBatch, remaining.Count);
                await store(remaining.GetRange(0, count), limited.Token);
                remaining.RemoveRange(0, count);
            }
            catch (Exception ex) when (!stopping.IsCancellationRequested)
            {
                logger.LogError(ex, "{Count} ticks of the closed session are not stored yet; the write is retried.", remaining.Count);
                try { await Task.Delay(retryDelay ?? RetryDelay, stopping); }
                catch (OperationCanceledException) { }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Count} ticks of the closed session were not stored: the service is stopping.", remaining.Count);
                return false;
            }

            if (stopping.IsCancellationRequested && remaining.Count > 0) return false;
        }

        lock (_sync) _unstored = 0;
        return true;
    }

    /// <summary>What still keeps the Host's session from being complete; empty when it is.</summary>
    public IReadOnlyList<string> Blockers(DateOnly day)
    {
        lock (_sync)
        {
            if (_collected != day)
                return [_unstored > 0 ? $"{_unstored} buffered ticks are not stored" : "today's market data collection has not completed"];
            var blockers = new List<string>();
            // a weekday without a single stored tick (a holiday, or a feed that never delivered) is left to the owner
            if (_stored == 0) blockers.Add("no tick was stored in this session");
            if (_finalBars != day) blockers.Add("the final volume bars are not written");
            return blockers;
        }
    }

    public long StoredTicks
    {
        get { lock (_sync) return _stored; }
    }
}

public static class HostSessionShutdownRegistration
{
    /// <summary>The Host's part of automatic shutdown. The progress record and the gate always exist (the writers report to them); the service that stops the Host only when enabled.</summary>
    public static IServiceCollection AddHostSessionShutdown(this IServiceCollection services, SessionShutdownOptions options)
    {
        services.AddSingleton(new HostSessionProgress(options.Enabled));
        services.AddSingleton(sp =>
        {
            var logger = sp.GetRequiredService<ILoggerFactory>().CreateLogger("SessionShutdown");
            return new SessionShutdownGate(options, SessionMarkers.Host, sp.GetRequiredService<TimeProvider>(),
                sp.GetRequiredService<IHostApplicationLifetime>().StopApplication, text => logger.LogWarning("{SessionShutdown}", text));
        });
        if (options.Enabled) services.AddHostedService<HostSessionShutdownService>();
        return services;
    }
}

/// <summary>Stops the Host once its session is complete. Registered only when automatic shutdown is enabled.</summary>
public sealed class HostSessionShutdownService(HostSessionProgress progress, SessionShutdownGate gate, ITelegramNotifier telegram) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested && !gate.Completed)
            {
                await CheckAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        if (!gate.IsDue()) return;
        var blockers = progress.Blockers(gate.Today);
        if (blockers.Count == 0) gate.Complete($"feed disconnected, {progress.StoredTicks} ticks stored since this process started, final volume bars written");
        else if (gate.ReportBlocked(blockers) is { } alert) await telegram.SendAsync(NotificationCategory.LivePipelineError, alert, ct);
    }
}
