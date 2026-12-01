using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NiftySignal.AdaptiveObserverData;
using NiftySignal.Domain;
using NiftySignal.Notifications;

namespace NiftySignal.Dashboard.Services;

/// <summary>The Dashboard's own part of "SessionShutdown". The retry window is a starting value.</summary>
public sealed record DashboardShutdownOptions
{
    /// <summary>Services whose completion marker of today is required.</summary>
    public IReadOnlyList<string> RequiredServices { get; init; } = [SessionMarkers.Host, SessionMarkers.Observer, SessionMarkers.Execution];
    /// <summary>Send one Telegram message when the session is complete.</summary>
    public bool Telegram { get; init; } = true;
    /// <summary>How long after the last required service completed queued screenshots and the completion message are still waited for. Afterwards they are retained and the Dashboard stops.</summary>
    public TimeSpan DeliveryGrace { get; init; } = TimeSpan.FromMinutes(10);

    public static DashboardShutdownOptions Bind(Func<string, string?> value)
    {
        var d = new DashboardShutdownOptions();
        var required = value("RequiredServices") is { Length: > 0 } text
            ? text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(s => s.ToLowerInvariant()).ToArray()
            : [.. d.RequiredServices];
        if (required.Length == 0 || required.Any(s => s is not (SessionMarkers.Host or SessionMarkers.Observer or SessionMarkers.Execution)))
            throw new InvalidOperationException($"{SessionShutdownOptions.SectionName}:RequiredServices is a comma separated list of host, observer, execution.");
        var grace = value("DeliveryGraceSeconds") is { Length: > 0 } g ? int.Parse(g, CultureInfo.InvariantCulture) : (int)d.DeliveryGrace.TotalSeconds;
        if (grace is < 0 or > 7200) throw new InvalidOperationException($"{SessionShutdownOptions.SectionName}:DeliveryGraceSeconds must be in [0, 7200].");
        return d with
        {
            RequiredServices = required,
            Telegram = value("Telegram") is { Length: > 0 } t ? bool.Parse(t) : d.Telegram,
            DeliveryGrace = TimeSpan.FromSeconds(grace),
        };
    }
}

/// <summary>When the screenshot worker last finished a scheduling pass, so the shutdown knows the closed session's captures have been queued.</summary>
public sealed class ScreenshotCycleState
{
    long _ticks;

    public void Scheduled(DateTimeOffset passStartedUtc) => Interlocked.Exchange(ref _ticks, passStartedUtc.UtcTicks);

    public DateTimeOffset? LastScheduledPassUtc => Interlocked.Read(ref _ticks) is var t and > 0 ? new DateTimeOffset(t, TimeSpan.Zero) : null;
}

/// <summary>Today's screenshot jobs that are not finished.</summary>
public sealed record ScreenshotBacklog(int InFlight, int Pending);

/// <summary>
/// Stops the Dashboard after the other services reported completion, today's screenshots are delivered or durably queued, and the completion message was attempted. Registered only when enabled.
/// <paramref name="backlog"/> is null when screenshots are not being produced by this process.
/// </summary>
public sealed class DashboardSessionShutdownService(
    SessionShutdownGate gate, DashboardShutdownOptions options, ITelegramTextSender telegram, TimeProvider clock, ScreenshotCycleState screenshots,
    Func<DateOnly, CancellationToken, Task<ScreenshotBacklog>>? backlog, ILogger<DashboardSessionShutdownService> logger) : BackgroundService
{
    bool _noticeSent;

    string PendingNoticePath => Path.Combine(gate.Options.MarkerDirectory, "dashboard-pending-notice.txt");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await SendRetainedNoticeAsync(stoppingToken);
            while (!stoppingToken.IsCancellationRequested && !gate.Completed)
            {
                try { await CheckAsync(stoppingToken); }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested) { logger.LogError(ex, "Dashboard session shutdown check failed; the Dashboard stays running."); }
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task CheckAsync(CancellationToken ct)
    {
        if (!gate.IsDue()) return;
        var day = gate.Today;
        var markers = options.RequiredServices.Select(s => (Service: s, Marker: SessionMarkers.Read(gate.Options.MarkerDirectory, s, day))).ToList();
        var missing = markers.Where(m => m.Marker is null).Select(m => $"the {m.Service} service has not completed its session").ToList();
        if (missing.Count > 0) { await ReportAsync(missing, ct); return; }

        var completedAt = markers.Max(m => m.Marker!.CompletedAtUtc);
        var graceOver = clock.GetUtcNow() - completedAt >= options.DeliveryGrace;
        var retained = 0;
        if (backlog is not null)
        {
            // the captures of the final bars are queued by a pass that started after the last service completed
            if (screenshots.LastScheduledPassUtc is not { } pass || pass <= completedAt) { await ReportAsync(["the final screenshots are not scheduled yet"], ct); return; }
            var jobs = await backlog(day, ct);
            if (jobs.InFlight > 0) { await ReportAsync([$"{jobs.InFlight} screenshot(s) are being captured or sent"], ct); return; }
            if (jobs.Pending > 0 && !graceOver) { await ReportAsync([$"{jobs.Pending} screenshot(s) are queued"], ct); return; }
            retained = jobs.Pending;
        }

        var detail = $"{string.Join(", ", options.RequiredServices)} complete" + (retained > 0 ? $"; {retained} screenshot(s) retained for a later start" : "");
        if (options.Telegram && !_noticeSent)
        {
            var notice = $"NiftySignal session {day.ToString("dd-MMM-yyyy", CultureInfo.InvariantCulture)} complete: {detail}. Services are stopping.";
            var result = await telegram.SendAsync(notice, ct);
            if (result.Outcome == TelegramDocumentOutcome.Rejected)
            {
                logger.LogWarning("The session completion message was not delivered: {Error}", result.Error);
                if (!graceOver) return;
                // retained on disk and sent at the next start; if even that fails, the Dashboard stays up
                Directory.CreateDirectory(gate.Options.MarkerDirectory);
                await File.WriteAllTextAsync(PendingNoticePath, notice, ct);
            }

            _noticeSent = true;
        }

        gate.Complete(detail);
    }

    async Task ReportAsync(IReadOnlyList<string> reasons, CancellationToken ct)
    {
        if (gate.ReportBlocked(reasons) is { } alert && options.Telegram) await telegram.SendAsync(alert, ct);
    }

    /// <summary>A completion message retained by an earlier run is sent once more; it stays on disk while Telegram rejects it.</summary>
    internal async Task SendRetainedNoticeAsync(CancellationToken ct)
    {
        try
        {
            if (!options.Telegram || !File.Exists(PendingNoticePath)) return;
            var result = await telegram.SendAsync("(delayed) " + await File.ReadAllTextAsync(PendingNoticePath, ct), ct);
            if (result.Outcome != TelegramDocumentOutcome.Rejected) File.Delete(PendingNoticePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "A retained session completion message could not be read or removed.");
        }
    }

    public static async Task<ScreenshotBacklog> ReadBacklogAsync(IDbContextFactory<AdaptiveObserverDbContext> factory, DateOnly day, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var today = db.ScreenshotJobs.AsNoTracking().Where(x => x.TradeDate == day);
        return new ScreenshotBacklog(
            await today.CountAsync(x => x.Status == AdaptiveScreenshotStatus.Capturing || x.Status == AdaptiveScreenshotStatus.Sending, ct),
            await today.CountAsync(x => x.Status == AdaptiveScreenshotStatus.Pending, ct));
    }
}
